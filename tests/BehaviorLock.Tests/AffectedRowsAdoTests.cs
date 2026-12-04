using System.Data.Common;
using System.Net;
using System.Text.Json;
using Dapper;
using Microsoft.Extensions.DependencyInjection;

namespace BehaviorLock.Tests;

/// <summary>
/// A guarded connection gives the number of rows that a command changed to the guard, after the command ran:
/// from ExecuteNonQuery, from ExecuteScalar and from a reader when it closes.
/// <para>
/// The table <c>Products</c> has the ids 1 and 2, and <see cref="AdoApi.AddProducts"/> adds the next ones.
/// A command for the ids up to n then changes n rows.
/// </para>
/// </summary>
public sealed class AffectedRowsAdoTests : IDisposable
{
    private const string Rename = "UPDATE Products SET Name = Name WHERE Id <= @max";
    private const string RenameShape = "UPDATE Products SET Name = Name WHERE Id <= ?";
    private const string RenameReturning = Rename + " RETURNING Id";
    private const string RenameReturningShape = RenameShape + " RETURNING Id";
    private const string Delete = "DELETE FROM Products WHERE Id <= @max";
    private const string DeleteShape = "DELETE FROM Products WHERE Id <= ?";
    private const string Copy = "INSERT INTO Products (Name, Price) SELECT Name, Price FROM Products WHERE Id <= @max RETURNING Id";
    private const string CopyShape = "INSERT INTO Products (Name, Price) SELECT Name, Price FROM Products WHERE Id <= ? RETURNING Id";
    private const string DiscountShape = "UPDATE Products SET Price = Price / ? WHERE Name LIKE ?";

    private readonly string _directory = Directory.CreateTempSubdirectory("behaviorlock-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    /// <summary>Each way to run a command that can change rows.</summary>
    public static TheoryData<string> Ways =>
    [
        "ExecuteNonQuery",
        "ExecuteNonQueryAsync",
        "Dapper Execute",
        "Dapper ExecuteAsync",
        "ExecuteScalar",
        "ExecuteScalarAsync",
        "Dapper Query",
    ];

    [Fact]
    public async Task Learn_mode_records_the_highest_number_of_changed_rows_of_each_command()
    {
        var path = Path.Combine(_directory, "behavior.lock.json");
        await using (var api = await AdoApi.StartAsync(GuardMode.Learn, path))
        {
            api.AddProducts(20);
            using var job = api.BeginJob();
            await using var connection = api.CreateConnection();
            await connection.OpenAsync();

            Assert.Equal(1, await Run(connection, "ExecuteNonQuery", 1));
            Assert.Equal(3, await Run(connection, "ExecuteNonQueryAsync", 3));
            Assert.Equal(2, await Run(connection, "Dapper Query", 2));
            Assert.Equal(23L, connection.ExecuteScalar<long>(Copy, new { max = 2 }));
            Assert.Equal(1, connection.Execute(Delete, new { max = 1 }));

            // A SELECT changes nothing, and the database says -1: not known.
            Assert.Equal(-1, connection.Execute("SELECT COUNT(*) FROM Products"));
            Assert.Equal(23L, connection.ExecuteScalar<long>("SELECT COUNT(*) FROM Products"));
        }

        Assert.Equal(
            [
                $"affected: up to 1 from {DeleteShape}",
                $"affected: up to 10 from {CopyShape}",
                $"affected: up to 10 from {RenameShape}",
                $"affected: up to 10 from {RenameReturningShape}",
            ],
            ReadFile(path)[AdoApi.Job].Where(entry => entry.StartsWith("affected:")));
    }

    [Theory]
    [MemberData(nameof(Ways))]
    public async Task Enforce_mode_lets_every_number_up_to_the_limit_pass_and_blocks_a_higher_one(string way)
    {
        var shape = ShapeOf(way);
        await using var api = await StartWithJob(GuardMode.Enforce, $"sql: {shape}", $"affected: up to 10 from {shape}");
        api.AddProducts(20);

        using var job = api.BeginJob();
        await using var connection = api.CreateConnection();
        await connection.OpenAsync();

        Assert.Equal(10, await Run(connection, way, 10));
        var exception = await Assert.ThrowsAsync<GuardViolationException>(() => Run(connection, way, 11));

        Assert.Equal(ResourceAccess.Affected(shape, 100), exception.Violation.Access);
        Assert.Equal([new GuardViolation(AdoApi.Job, ResourceAccess.Affected(shape, 100), Blocked: true)], api.Violations.Items);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_blocked_write_is_undone_only_in_a_transaction_of_the_app(bool inTransaction)
    {
        await using var api = await StartWithJob(GuardMode.Enforce, $"sql: {DeleteShape}", $"affected: up to 1 from {DeleteShape}");
        api.AddProducts(20);

        using (api.BeginJob())
        {
            await using var connection = api.CreateConnection();
            await connection.OpenAsync();
            await using var transaction = inTransaction ? await connection.BeginTransactionAsync() : null;

            await Assert.ThrowsAsync<GuardViolationException>(() => connection.ExecuteAsync(Delete, new { max = 5 }, transaction));

            // The app does not commit after the exception, so the transaction is rolled back when it is disposed.
        }

        // Without a transaction the five rows were deleted before the number was known.
        Assert.Equal(inTransaction ? 22 : 17, api.Scalar("SELECT COUNT(*) FROM Products"));
    }

    [Fact]
    public async Task A_blocked_request_gets_a_403_but_its_write_without_a_transaction_stays()
    {
        const string Endpoint = "POST /dapper/products/discount";
        var path = WriteProfile(new()
        {
            [Endpoint] = [$"sql: {DiscountShape}", $"affected: up to 1 from {DiscountShape}"],
        });
        await using var api = await AdoApi.StartAsync(GuardMode.Enforce, path);
        api.AddProducts(20);

        using var legal = await api.Client.PostAsync("/dapper/products/discount?name=Lap%25", null);
        using var blocked = await api.Client.PostAsync("/dapper/products/discount?name=%25", null);

        Assert.Equal(HttpStatusCode.OK, legal.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, blocked.StatusCode);
        Assert.Empty(await blocked.Content.ReadAsStringAsync());
        Assert.Equal([new GuardViolation(Endpoint, ResourceAccess.Affected(DiscountShape, 100), Blocked: true)], api.Violations.Items);

        // The UPDATE ran in auto-commit mode. The guard stopped the request and reported it, but the 20 cables
        // still got the new price.
        Assert.Equal(20, api.Scalar("SELECT COUNT(*) FROM Products WHERE Price = 2.5"));
    }

    [Fact]
    public async Task A_profile_without_the_entry_does_not_check_the_number()
    {
        await using var api = await StartWithJob(GuardMode.Enforce, $"sql: {RenameShape}");
        api.AddProducts(20);

        using var job = api.BeginJob();
        await using var connection = api.CreateConnection();

        Assert.Equal(22, connection.Execute(Rename, new { max = 22 }));
        Assert.Empty(api.Violations.Items);
    }

    [Fact]
    public async Task The_option_check_limits_turns_the_check_off()
    {
        var path = WriteProfile(new() { [AdoApi.Job] = [$"sql: {RenameShape}", $"affected: up to 1 from {RenameShape}"] });
        await using var api = await AdoApi.StartAsync(GuardMode.Enforce, path, options => options.CheckLimits = false);
        api.AddProducts(20);

        using var job = api.BeginJob();
        await using var connection = api.CreateConnection();

        Assert.Equal(22, connection.Execute(Rename, new { max = 22 }));
        Assert.Empty(api.Violations.Items);
    }

    [Fact]
    public async Task A_higher_number_is_only_reported_when_limits_are_not_enforced()
    {
        var path = WriteProfile(new() { [AdoApi.Job] = [$"sql: {RenameShape}", $"affected: up to 1 from {RenameShape}"] });
        await using var api = await AdoApi.StartAsync(GuardMode.Enforce, path, options => options.EnforceLimits = false);
        api.AddProducts(20);

        using var job = api.BeginJob();
        await using var connection = api.CreateConnection();

        Assert.Equal(22, await connection.ExecuteAsync(Rename, new { max = 22 }));
        Assert.Equal([new GuardViolation(AdoApi.Job, ResourceAccess.Affected(RenameShape, 100), Blocked: false)], api.Violations.Items);
    }

    // The commands with a reader need a result, so they return the ids of the changed rows.
    private static string ShapeOf(string way) =>
        way is "ExecuteScalar" or "ExecuteScalarAsync" or "Dapper Query" ? RenameReturningShape : RenameShape;

    /// <summary>Runs the rename for the ids up to <paramref name="max"/> in the given way. Returns the number of changed rows.</summary>
    private static async Task<long> Run(DbConnection connection, string way, long max)
    {
        switch (way)
        {
            case "Dapper Execute":
                return connection.Execute(Rename, new { max });
            case "Dapper ExecuteAsync":
                return await connection.ExecuteAsync(Rename, new { max });
            case "Dapper Query":
                return connection.Query<long>(RenameReturning, new { max }).Count();
        }

        await using var command = connection.CreateCommand();
        command.CommandText = ShapeOf(way) == RenameShape ? Rename : RenameReturning;
        var parameter = command.CreateParameter();
        parameter.ParameterName = "@max";
        parameter.Value = max;
        command.Parameters.Add(parameter);

        switch (way)
        {
            case "ExecuteNonQuery":
                return command.ExecuteNonQuery();
            case "ExecuteNonQueryAsync":
                return await command.ExecuteNonQueryAsync();
            case "ExecuteScalar":
                // The first changed row has the id 1.
                Assert.Equal(1L, command.ExecuteScalar());
                return max;
            case "ExecuteScalarAsync":
                Assert.Equal(1L, await command.ExecuteScalarAsync());
                return max;
            default:
                throw new ArgumentOutOfRangeException(nameof(way), way, null);
        }
    }

    private Task<AdoApi> StartWithJob(GuardMode mode, params string[] entries) =>
        AdoApi.StartAsync(mode, WriteProfile(new() { [AdoApi.Job] = entries }));

    private string WriteProfile(Dictionary<string, string[]> content)
    {
        var path = Path.Combine(_directory, $"{Guid.NewGuid():N}.json");
        File.WriteAllText(path, JsonSerializer.Serialize(content));
        return path;
    }

    private static Dictionary<string, string[]> ReadFile(string path) =>
        JsonSerializer.Deserialize<Dictionary<string, string[]>>(File.ReadAllText(path))!;
}
