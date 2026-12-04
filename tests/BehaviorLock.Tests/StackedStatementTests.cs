using System.Data.Common;
using System.Text.Json;
using Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SampleApi;

namespace BehaviorLock.Tests;

/// <summary>
/// A stacked injection adds a statement to a query, for example <c>5; DELETE FROM Orders WHERE Id = 7</c>.
/// Each statement alone can be legal for the endpoint. So a statement of a command with several statements is
/// a <c>sql-batch</c> access, and a statement that the profile has only as a command of its own is never
/// allowed in such a command.
/// </summary>
public sealed class StackedStatementTests : IDisposable
{
    private const string Endpoint = "GET /orders/{id}";
    private const string Select = "SELECT * FROM Orders WHERE Id = ?";
    private const string Delete = "DELETE FROM Orders WHERE Id = ?";
    private const string Stacked = "SELECT * FROM Orders WHERE Id = 5; DELETE FROM Orders WHERE Id = 7";
    private const string EfScope = "job import";

    private const string OldProfileHint =
        "The profile has this statement only as a command of its own, not in a command with several statements. " +
        "This can be an injection that added a statement. " +
        "If an older version of BehaviorLock recorded the profile, record it again.";

    private static readonly DbParameterCollection NoParameters = new SqliteCommand().Parameters;

    private readonly string _directory = Directory.CreateTempSubdirectory("behaviorlock-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void A_stacked_statement_is_blocked_also_when_the_endpoint_runs_it_as_a_command_of_its_own()
    {
        var sink = new CollectingSink();
        var commands = Commands(GuardMode.Enforce, Profile($"sql: {Select}", $"sql: {Delete}"), sink);

        var exception = Assert.Throws<GuardViolationException>(() => Check(commands, Stacked));

        // The first statement is blocked already, so the DELETE is never checked and never runs.
        var violation = Assert.Single(sink.Items);
        Assert.Equal(ResourceAccess.SqlBatch(Select), violation.Access);
        Assert.Equal(violation, exception.Violation);

        // The hint names both causes: the profile of an older version, and an injection like this one.
        Assert.Equal(OldProfileHint, violation.Hint);
    }

    [Fact]
    public void Each_statement_alone_still_passes()
    {
        var commands = Commands(GuardMode.Enforce, Profile($"sql: {Select}", $"sql: {Delete}"));

        Check(commands, "SELECT * FROM Orders WHERE Id = 5");
        Check(commands, "DELETE FROM Orders WHERE Id = 7");
    }

    [Theory]
    [InlineData("SELECT * FROM Orders WHERE Id = 5;")]
    [InlineData("SELECT * FROM Orders WHERE Id = 5 ;;  ")]
    [InlineData(";SELECT * FROM Orders WHERE Id = 5")]
    public void A_semicolon_without_a_second_statement_keeps_one_statement(string sql)
    {
        var commands = Commands(GuardMode.Enforce, Profile($"sql: {Select}"));

        Assert.Equal([ResourceAccess.Sql(Select)], Check(commands, sql).Statements);
    }

    [Theory]
    [InlineData("SELECT * FROM Orders WHERE Note = 'a; b'", "SELECT * FROM Orders WHERE Note = ?")]
    [InlineData("SELECT * FROM Orders /* a; b */ WHERE Id = 1", "SELECT * FROM Orders /* a; b */ WHERE Id = ?")]
    [InlineData("SELECT * FROM Orders -- a; b\nWHERE Id = 1", "SELECT * FROM Orders -- a; b WHERE Id = ?")]
    [InlineData("SELECT * FROM [Or;ders] WHERE Id = 1", "SELECT * FROM [Or;ders] WHERE Id = ?")]
    public void A_semicolon_in_a_string_a_comment_or_a_name_does_not_split_the_command(string sql, string shape)
    {
        var commands = Commands(GuardMode.Learn, new EndpointProfile());

        Assert.Equal([ResourceAccess.Sql(shape)], Check(commands, sql).Statements);
    }

    [Fact]
    public void A_comment_after_the_last_semicolon_is_a_second_statement()
    {
        var commands = Commands(GuardMode.Learn, new EndpointProfile());

        Assert.Equal(
            [ResourceAccess.SqlBatch(Select), ResourceAccess.SqlBatch("-- note")],
            Check(commands, "SELECT * FROM Orders WHERE Id = 5; -- note").Statements);
    }

    [Fact]
    public void Equal_statements_still_make_a_command_with_several_statements()
    {
        var commands = Commands(GuardMode.Learn, new EndpointProfile());
        const string Insert = "INSERT INTO Orders (Total) VALUES (?)";

        var shapes = Check(commands, "INSERT INTO Orders (Total) VALUES (1); INSERT INTO Orders (Total) VALUES (2); INSERT INTO Orders (Total) VALUES (3)");

        Assert.Equal([ResourceAccess.SqlBatch(Insert), ResourceAccess.SqlBatch(Insert), ResourceAccess.SqlBatch(Insert)], shapes.Statements);

        // The key of the row limit does not change: equal statements give the limit of that one shape.
        Assert.Equal(ResourceAccess.Rows(Insert, 0), shapes.Rows);
    }

    [Fact]
    public void A_command_that_is_not_normalized_is_one_statement_also_with_a_semicolon()
    {
        var commands = Commands(GuardMode.Learn, new EndpointProfile());

        // MySQL can read the backslash as an escape, so the end of the string is in doubt.
        const string Sql = @"SELECT * FROM Orders WHERE Note = 'a\'; DELETE FROM Orders; -- '";
        var shapes = commands.Check(Sql, SqlDialect.MySql, NoParameters);

        Assert.Equal([ResourceAccess.Sql(Sql)], shapes.Statements);
    }

    [Fact]
    public void A_stored_procedure_is_one_statement()
    {
        var commands = Commands(GuardMode.Learn, new EndpointProfile());

        Assert.Equal(
            [ResourceAccess.Sql("procedure dbo.Clean; DROP TABLE Orders")],
            commands.CheckName(System.Data.CommandType.StoredProcedure, "dbo.Clean; DROP TABLE Orders").Statements);
    }

    [Fact]
    public void A_recorded_command_with_several_statements_passes_with_another_number_of_equal_statements()
    {
        // In the form that EF Core gives for SQL Server: the number of INSERT statements depends on the data.
        const string Insert = "INSERT INTO [Products] ([Name], [Price]) OUTPUT INSERTED.[Id] VALUES (?)";
        var profile = new EndpointProfile();
        var learn = Commands(GuardMode.Learn, profile);
        learn.Check(SqlServerBatch(2), SqlDialect.SqlServer, NoParameters);

        Assert.Equal(
            [$"sql-batch: {Insert}", "sql-batch: SET IMPLICIT_TRANSACTIONS OFF", "sql-batch: SET NOCOUNT ON"],
            profile.ToDictionary()[Endpoint]);

        var enforce = Commands(GuardMode.Enforce, profile);
        enforce.Check(SqlServerBatch(5), SqlDialect.SqlServer, NoParameters);
        enforce.Check(SqlServerBatch(1), SqlDialect.SqlServer, NoParameters);
    }

    [Fact]
    public void A_statement_that_was_recorded_only_in_a_command_with_several_statements_is_blocked_alone()
    {
        var commands = Commands(GuardMode.Enforce, Profile($"sql-batch: {Select}", "sql-batch: SELECT changes()"));

        Check(commands, "SELECT * FROM Orders WHERE Id = 5; SELECT changes()");
        var exception = Assert.Throws<GuardViolationException>(() => Check(commands, "SELECT changes()"));

        Assert.Equal(ResourceAccess.Sql("SELECT changes()"), exception.Violation.Access);
        Assert.Null(exception.Violation.Hint);
    }

    [Fact]
    public void Learn_mode_records_the_statements_of_a_command_with_several_statements_as_sql_batch()
    {
        var profile = new EndpointProfile();
        var commands = Commands(GuardMode.Learn, profile);

        Check(commands, "SELECT * FROM Orders WHERE Id = 5");
        Check(commands, "UPDATE Orders SET Total = 1 WHERE Id = 5; SELECT changes()");

        Assert.Equal(
            [
                "sql-batch: SELECT changes()",
                "sql-batch: UPDATE Orders SET Total = ? WHERE Id = ?",
                $"sql: {Select}",
            ],
            profile.ToDictionary()[Endpoint]);
    }

    [Fact]
    public void A_profile_of_an_older_version_gets_a_hint_to_record_it_again()
    {
        // An older version recorded each statement of this command as a plain sql entry.
        var commands = Commands(GuardMode.Enforce, Profile("sql: UPDATE Orders SET Total = ? WHERE Id = ?", "sql: SELECT changes()"));

        var exception = Assert.Throws<GuardViolationException>(() =>
            Check(commands, "UPDATE Orders SET Total = 1 WHERE Id = 5; SELECT changes()"));

        Assert.Equal(ResourceAccess.SqlBatch("UPDATE Orders SET Total = ? WHERE Id = ?"), exception.Violation.Access);
        Assert.Equal(OldProfileHint, exception.Violation.Hint);
        Assert.Equal(
            $"BehaviorLock blocked 'sql-batch: UPDATE Orders SET Total = ? WHERE Id = ?' for endpoint '{Endpoint}'. {OldProfileHint}",
            exception.Message);
    }

    [Fact]
    public async Task Ado_net_blocks_a_stacked_statement_in_each_way_to_run_a_command()
    {
        await using var api = await StartAdo(
            GuardMode.Enforce,
            "sql: SELECT Id, Name, Price FROM Products WHERE Id = ?",
            "sql: DELETE FROM Products WHERE Id = ?");
        using var job = api.BeginJob();
        using var connection = api.CreateConnection();
        await connection.OpenAsync();

        const string Injected = "SELECT Id, Name, Price FROM Products WHERE Id = 1; DELETE FROM Products WHERE Id = 2";
        using var command = connection.CreateCommand();
        command.CommandText = Injected;

        Assert.Throws<GuardViolationException>(() => command.ExecuteNonQuery());
        Assert.Throws<GuardViolationException>(() => command.ExecuteScalar());
        Assert.Throws<GuardViolationException>(() => command.ExecuteReader());
        await Assert.ThrowsAsync<GuardViolationException>(() => command.ExecuteNonQueryAsync());
        await Assert.ThrowsAsync<GuardViolationException>(() => command.ExecuteScalarAsync());
        await Assert.ThrowsAsync<GuardViolationException>(() => command.ExecuteReaderAsync());
        await Assert.ThrowsAsync<GuardViolationException>(() => connection.QueryAsync<AdoProduct>(Injected));

        Assert.Equal(2, api.Scalar("SELECT COUNT(*) FROM Products"));
        Assert.Equal(7, api.Violations.Items.Count);
        Assert.All(
            api.Violations.Items,
            violation => Assert.Equal(ResourceAccess.SqlBatch("SELECT Id, Name, Price FROM Products WHERE Id = ?"), violation.Access));

        // Each statement alone is still legal.
        Assert.Equal("Laptop", (await connection.QuerySingleAsync<AdoProduct>("SELECT Id, Name, Price FROM Products WHERE Id = @id", new { id = 1 })).Name);
        Assert.Equal(0, await connection.ExecuteAsync("DELETE FROM Products WHERE Id = @id", new { id = 99 }));
    }

    [Fact]
    public async Task Ado_net_passes_a_recorded_command_with_several_statements_and_another_number_of_inserts()
    {
        var path = Path.Combine(_directory, "ado.json");
        await using (var learn = await AdoApi.StartAsync(GuardMode.Learn, path))
        using (learn.BeginJob())
        using (var connection = learn.CreateConnection())
        {
            connection.Execute(Inserts(2), new { name = "Cable" });

            // One command has one number of changed rows: the two inserts give the step 10.
            Assert.Equal(
                [
                    "affected: up to 10 from INSERT INTO Products (Name, Price) VALUES (?, ?); SELECT changes()",
                    "sql-batch: INSERT INTO Products (Name, Price) VALUES (?, ?)",
                    "sql-batch: SELECT changes()",
                ],
                learn.Services.GetRequiredService<EndpointProfile>().ToDictionary()[AdoApi.Job]);
        }

        await using var api = await AdoApi.StartAsync(GuardMode.Enforce, path);
        using var job = api.BeginJob();
        using var guarded = api.CreateConnection();

        Assert.Equal(1, await guarded.ExecuteScalarAsync<long>(Inserts(5), new { name = "Cable" }));
        Assert.Equal(7, api.Scalar("SELECT COUNT(*) FROM Products"));

        // A statement of the recorded command alone was never recorded as a command of its own.
        var exception = Assert.Throws<GuardViolationException>(() => guarded.ExecuteScalar<long>("SELECT changes()"));
        Assert.Equal(ResourceAccess.Sql("SELECT changes()"), exception.Violation.Access);
    }

    [Fact]
    public async Task Ado_net_logs_the_hint_for_a_profile_of_an_older_version()
    {
        await using var api = await StartAdo(
            GuardMode.Enforce,
            "sql: SELECT Id, Name, Price FROM Products ORDER BY Id",
            "sql: SELECT Email FROM Users ORDER BY Id");
        using var job = api.BeginJob();
        using var connection = api.CreateConnection();

        var exception = Assert.Throws<GuardViolationException>(() =>
            connection.QueryMultiple("SELECT Id, Name, Price FROM Products ORDER BY Id; SELECT Email FROM Users ORDER BY Id"));

        Assert.Equal(OldProfileHint, exception.Violation.Hint);
        Assert.Contains(
            $"BehaviorLock violation (blocked): endpoint '{AdoApi.Job}' attempted " +
            $"'sql-batch: SELECT Id, Name, Price FROM Products ORDER BY Id'. {OldProfileHint}",
            api.Logs.Warnings);
    }

    [Fact]
    public async Task Ef_core_with_sqlite_sends_one_statement_per_command_when_it_saves()
    {
        await using var api = new GuardedApi(GuardMode.Learn, Path.Combine(_directory, "ef.json"));

        await InScope(api, async db =>
        {
            db.Products.AddRange(new Product { Name = "Cable", Price = 5 }, new Product { Name = "Plug", Price = 3 });
            await db.SaveChangesAsync();

            foreach (var product in db.Products.Local)
            {
                product.Price++;
            }

            await db.SaveChangesAsync();
        });

        // SQLite has no batches in EF Core: each row is a command of its own, with RETURNING in place of a
        // second statement. So the entries are plain sql entries, as before.
        Assert.Equal(
            [
                "affected: up to 1 from INSERT INTO \"Products\" (\"Name\", \"Price\") VALUES (?) RETURNING \"Id\"",
                "affected: up to 1 from UPDATE \"Products\" SET \"Price\" = ? WHERE \"Id\" = ? RETURNING ?",
                "rows: up to 1 from INSERT INTO \"Products\" (\"Name\", \"Price\") VALUES (?) RETURNING \"Id\"",
                "rows: up to 1 from UPDATE \"Products\" SET \"Price\" = ? WHERE \"Id\" = ? RETURNING ?",
                "sql: INSERT INTO \"Products\" (\"Name\", \"Price\") VALUES (?) RETURNING \"Id\"",
                "sql: UPDATE \"Products\" SET \"Price\" = ? WHERE \"Id\" = ? RETURNING ?",
            ],
            api.Services.GetRequiredService<EndpointProfile>().ToDictionary()[EfScope]);
    }

    [Fact]
    public async Task Ef_core_blocks_a_stacked_statement_and_passes_a_recorded_command_with_several_statements()
    {
        var path = Path.Combine(_directory, "ef.json");
        await using (var learn = new GuardedApi(GuardMode.Learn, path))
        {
            await InScope(learn, async db =>
            {
                await db.Database.SqlQueryRaw<int>("SELECT Id AS Value FROM Products WHERE Id = {0}", 1).ToListAsync();
                await db.Database.ExecuteSqlRawAsync("DELETE FROM Products WHERE Id = {0}", 99);
                await db.Database.ExecuteSqlRawAsync(EfInserts(2), "Cable");
                db.Products.AddRange(Products(2));
                await db.SaveChangesAsync();
            });

            Assert.Equal(
                [
                    "sql-batch: INSERT INTO Products (Name, Price) VALUES (?, ?)",
                    "sql-batch: SELECT changes()",
                ],
                learn.Services.GetRequiredService<EndpointProfile>().ToDictionary()[EfScope]
                    .Where(entry => entry.StartsWith("sql-batch: ", StringComparison.Ordinal)));
        }

        await using var api = new GuardedApi(GuardMode.Enforce, path);
        await InScope(api, async db =>
        {
            // The recorded command with five INSERT statements in place of two, and EF Core with five rows.
            await db.Database.ExecuteSqlRawAsync(EfInserts(5), "Cable");
            db.Database.ExecuteSqlRaw(EfInserts(1), "Cable");
            db.Products.AddRange(Products(5));
            await db.SaveChangesAsync();

            // Both statements are legal alone, but not together.
            await Assert.ThrowsAsync<GuardViolationException>(() => db.Database
                .SqlQueryRaw<int>("SELECT Id AS Value FROM Products WHERE Id = {0}; DELETE FROM Products WHERE Id = 2", 1)
                .ToListAsync());
            Assert.Throws<GuardViolationException>(() => db.Database
                .ExecuteSqlRaw("SELECT Id AS Value FROM Products WHERE Id = {0}; DELETE FROM Products WHERE Id = 2", 1));

            // A statement of the recorded command alone.
            Assert.Throws<GuardViolationException>(() => db.Database.ExecuteSqlRaw("SELECT changes()"));
        });

        Assert.Equal(1, await api.QueryDb(db => db.Products.CountAsync(product => product.Id == 2)));
        Assert.Equal(
            [
                ResourceAccess.SqlBatch("SELECT Id AS Value FROM Products WHERE Id = ?"),
                ResourceAccess.SqlBatch("SELECT Id AS Value FROM Products WHERE Id = ?"),
                ResourceAccess.Sql("SELECT changes()"),
            ],
            api.Violations.Items.Select(violation => violation.Access));
    }

    private static IEnumerable<Product> Products(int count) =>
        Enumerable.Range(1, count).Select(i => new Product { Name = $"Cable {i}", Price = 5 });

    /// <summary>Like a batch of EF Core for SQL Server, with this number of INSERT statements.</summary>
    private static string SqlServerBatch(int inserts) =>
        "SET IMPLICIT_TRANSACTIONS OFF;\nSET NOCOUNT ON;\n" + string.Concat(Enumerable.Range(0, inserts).Select(i =>
            $"INSERT INTO [Products] ([Name], [Price])\nOUTPUT INSERTED.[Id]\nVALUES (@p{2 * i}, @p{(2 * i) + 1});\n"));

    /// <summary>INSERT statements and the number of changed rows, in the form of Dapper.</summary>
    private static string Inserts(int count) =>
        string.Concat(Enumerable.Repeat("INSERT INTO Products (Name, Price) VALUES (@name, 5); ", count)) + "SELECT changes();";

    /// <summary>INSERT statements and the number of changed rows, in the form of EF Core raw SQL.</summary>
    private static string EfInserts(int count) =>
        string.Concat(Enumerable.Repeat("INSERT INTO Products (Name, Price) VALUES ({0}, 5); ", count)) + "SELECT changes();";

    private static async Task InScope(GuardedApi api, Func<ShopDb, Task> work)
    {
        using var scope = api.Services.CreateScope();
        using var guarded = api.Services.GetRequiredService<GuardScopes>().Begin(EfScope);
        await work(scope.ServiceProvider.GetRequiredService<ShopDb>());
    }

    private static CommandShapes Check(SqlCommandGuard commands, string sql) =>
        commands.Check(sql, SqlDialect.Standard, NoParameters);

    private static EndpointProfile Profile(params string[] entries) => new(new Dictionary<string, string[]> { [Endpoint] = entries });

    private static SqlCommandGuard Commands(GuardMode mode, EndpointProfile profile, CollectingSink? sink = null)
    {
        var accessor = new GuardContextAccessor { Current = new GuardContext(Endpoint) };
        return new SqlCommandGuard(
            new AccessGuard(accessor, profile, sink is null ? [] : [sink], new LiveSettings(mode)), new SqlNormalizer());
    }

    private Task<AdoApi> StartAdo(GuardMode mode, params string[] entries)
    {
        var path = Path.Combine(_directory, $"{Guid.NewGuid():N}.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new Dictionary<string, string[]> { [AdoApi.Job] = entries }));
        return AdoApi.StartAsync(mode, path);
    }
}
