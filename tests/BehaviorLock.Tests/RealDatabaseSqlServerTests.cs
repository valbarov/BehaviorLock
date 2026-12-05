using System.Data.Common;
using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;

namespace BehaviorLock.Tests;

/// <summary>
/// Runs the SQL Server rules of the normalizer, stacked statements and the limit for changed rows against a real
/// SQL Server with SqlClient. Each test of the rules runs a command on the server and compares what the server
/// did with the shape of the command: the server must read the command the way the normalizer does.
/// <para>
/// The table has 20 rows with the ids 1 to 20. The rows 1, 2 and 3 have the names alice, bob and carol. The
/// column <c>[it's]</c> has ten times the id, and the column <c>[a]]' OR 1=1 --]</c> has the id.
/// </para>
/// </summary>
public sealed class RealDatabaseSqlServerTests : IDisposable
{
    private const int AllRows = 20;

    private readonly string _directory = Directory.CreateTempSubdirectory("behaviorlock-").FullName;

    // A table of its own for each run: the test runs for two target frameworks, maybe at the same time.
    private readonly string _table = $"guarded_{Guid.NewGuid():N}";

    private readonly SqlNormalizer _normalizer = new();

    private static string ConnectionString => Environment.GetEnvironmentVariable(RealDatabaseTests.SqlServerVariable)!;

    private string ProfilePath => Path.Combine(_directory, "behavior.lock.json");

    private string Rename => $"UPDATE {_table} SET Name = Name WHERE Id <= @max";

    private string RenameShape => $"UPDATE {_table} SET Name = Name WHERE Id <= ?";

    // OUTPUT gives the ids of the changed rows, so the command has a result.
    private string RenameOutput => $"UPDATE {_table} SET Name = Name OUTPUT INSERTED.Id WHERE Id <= @max";

    private string RenameOutputShape => $"UPDATE {_table} SET Name = Name OUTPUT INSERTED.Id WHERE Id <= ?";

    private string Delete => $"DELETE FROM {_table} WHERE Id <= @max";

    private string DeleteShape => $"DELETE FROM {_table} WHERE Id <= ?";

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    /// <summary>Each way to run a command that can change rows.</summary>
    public static TheoryData<string> Ways =>
    [
        "ExecuteNonQuery",
        "ExecuteNonQueryAsync",
        "ExecuteScalar",
        "ExecuteScalarAsync",
        "Dapper Query",
    ];

    [RealDatabaseFact(RealDatabaseTests.SqlServerVariable)]
    public Task Dollar_identity_is_the_identity_column_and_stays_in_the_shape() => WithTable(async () =>
    {
        var legal = $"SELECT Name FROM {_table} WHERE Id = 2";
        var attack = $"SELECT Name FROM {_table} WHERE Id = $IDENTITY";

        // The column is compared with itself, so the condition is true for each row.
        Assert.Equal(["bob"], await Names(legal));
        Assert.Equal(AllRows, (await Names(attack)).Count);

        Assert.Equal([$"SELECT Name FROM {_table} WHERE Id = ?"], Shape(legal));
        Assert.Equal([attack], Shape(attack));
    });

    [RealDatabaseFact(RealDatabaseTests.SqlServerVariable)]
    public Task Dollar_with_digits_is_money_and_so_a_value() => WithTable(async () =>
    {
        Assert.Equal(5m, await Scalar("SELECT $5"));

        var money = $"SELECT Name FROM {_table} WHERE Id = $2";
        Assert.Equal(["bob"], await Names(money));
        Assert.Equal(Shape($"SELECT Name FROM {_table} WHERE Id = 2"), Shape(money));
    });

    [RealDatabaseFact(RealDatabaseTests.SqlServerVariable)]
    public Task A_quote_and_a_double_end_mark_in_brackets_are_part_of_the_name() => WithTable(async () =>
    {
        // [it's] is a column. The quote in it starts no string, so the number after it is still a value.
        var quote = $"SELECT [it's] FROM {_table} WHERE Id = 2";
        Assert.Equal(20, await Scalar(quote));
        Assert.Equal([$"SELECT [it's] FROM {_table} WHERE Id = ?"], Shape(quote));

        // "]]" is a ']' in the name. So the text in the brackets is one column name, and the "' OR 1=1 --" in it
        // does nothing. The normalizer keeps a command with "]]" as it is.
        var doubleEndMark = $"SELECT Name FROM {_table} WHERE [a]]' OR 1=1 --] = 2";
        Assert.Equal(["bob"], await Names(doubleEndMark));
        Assert.Equal([doubleEndMark], Shape(doubleEndMark));
    });

    [RealDatabaseFact(RealDatabaseTests.SqlServerVariable)]
    public Task A_comment_inside_a_comment_ends_where_the_normalizer_ends_it() => WithTable(async () =>
    {
        // If the first "*/" ended the comment, "OR 1=1 */" would be code, and here a syntax error.
        var nested = $"SELECT Name FROM {_table} WHERE Id = 2 /* a /* b */ OR 1=1 */";
        Assert.Equal(["bob"], await Names(nested));
        Assert.Equal([$"SELECT Name FROM {_table} WHERE Id = ? /* a /* b */ OR 1=1 */"], Shape(nested));

        // Without a second end mark the outer comment does not end.
        await Assert.ThrowsAsync<SqlException>(() => Names($"SELECT Name FROM {_table} WHERE Id = 2 /* a /* b */ OR 1=1"));
    });

    [RealDatabaseFact(RealDatabaseTests.SqlServerVariable)]
    public Task An_N_string_is_a_value() => WithTable(async () =>
    {
        var sql = $"SELECT Name FROM {_table} WHERE Name = N'bob'";
        Assert.Equal(["bob"], await Names(sql));
        Assert.Equal([$"SELECT Name FROM {_table} WHERE Name = N?"], Shape(sql));

        // A doubled quote is a quote in the string. The string ends at the same place for both.
        var quote = $"SELECT Name FROM {_table} WHERE Name = N'it''s'";
        Assert.Empty(await Names(quote));
        Assert.Equal(Shape(sql), Shape(quote));
    });

    [RealDatabaseFact(RealDatabaseTests.SqlServerVariable)]
    public Task A_colon_name_is_no_parameter() => WithTable(async () =>
    {
        // SQL Server reads ':' as a syntax error here, also when the command has a parameter of that name.
        var sql = $"SELECT Name FROM {_table} WHERE Id = :id";
        await Assert.ThrowsAsync<SqlException>(() => Names(sql, new SqlParameter("@id", 2)));

        Assert.Equal([sql], Shape(sql));
    });

    [RealDatabaseFact(RealDatabaseTests.SqlServerVariable)]
    public Task An_at_name_is_a_parameter_of_SqlClient() => WithTable(async () =>
    {
        var sql = $"SELECT Name FROM {_table} WHERE Id = @id";
        Assert.Equal(["bob"], await Names(sql, new SqlParameter("@id", 2)));

        Assert.Equal(Shape($"SELECT Name FROM {_table} WHERE Id = 2"), Shape(sql));
    });

    [RealDatabaseFact(RealDatabaseTests.SqlServerVariable)]
    public Task A_statement_that_an_injection_adds_to_a_single_query_is_blocked_and_does_not_run() => WithTable(async () =>
    {
        var query = $"SELECT Name FROM {_table} WHERE Id = @id";
        var delete = $"DELETE FROM {_table} WHERE Id = @id";
        var injected = $"SELECT Name FROM {_table} WHERE Id = 1; DELETE FROM {_table} WHERE Id = 2";

        // SQL Server runs both statements of the injected command. Here in a transaction that is rolled back.
        await using (var connection = new SqlConnection(ConnectionString))
        {
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            Assert.Equal(["alice"], await connection.QueryAsync<string>(injected, transaction: transaction));
            Assert.Equal(0, await connection.ExecuteScalarAsync<int>(
                $"SELECT COUNT(*) FROM {_table} WHERE Id = 2", transaction: transaction));
        }

        await using (var learning = await AdoApi.StartAsync(GuardMode.Learn, ProfilePath))
        using (learning.BeginJob())
        {
            await using var connection = new SqlConnection(ConnectionString).WithBehaviorLock(learning.Services);
            Assert.Equal(["alice"], await connection.QueryAsync<string>(query, new { id = 1 }));
            Assert.Equal(0, await connection.ExecuteAsync(delete, new { id = 99 }));
        }

        await using var api = await AdoApi.StartAsync(GuardMode.Enforce, ProfilePath);
        using (api.BeginJob())
        {
            await using var connection = new SqlConnection(ConnectionString).WithBehaviorLock(api.Services);
            var exception = await Assert.ThrowsAsync<GuardViolationException>(() => connection.QueryAsync<string>(injected));
            Assert.Equal(ResourceAccess.SqlBatch($"SELECT Name FROM {_table} WHERE Id = ?"), exception.Violation.Access);

            // Each statement alone is still legal.
            Assert.Equal(["bob"], await connection.QueryAsync<string>(query, new { id = 2 }));
            Assert.Equal(0, await connection.ExecuteAsync(delete, new { id = 99 }));
        }

        Assert.Equal(1, await Count("Id = 2"));
        Assert.Single(api.Violations.Items);
        Assert.Equal(["Microsoft.Data.SqlClient"], ReadProfile()["$database"]);
    });

    [RealDatabaseFact(RealDatabaseTests.SqlServerVariable)]
    public Task Learn_mode_records_the_changed_rows_of_ExecuteNonQuery_and_ExecuteScalar() => WithTable(async () =>
    {
        await using (var learning = await AdoApi.StartAsync(GuardMode.Learn, ProfilePath))
        using (learning.BeginJob())
        {
            await using var connection = new SqlConnection(ConnectionString).WithBehaviorLock(learning.Services);
            await connection.OpenAsync();

            Assert.Equal(3, await Run(connection, "ExecuteNonQuery", 3));
            Assert.Equal(1, await Run(connection, "ExecuteScalar", 1));
            Assert.Equal(1, await connection.ExecuteAsync(Delete, new { max = 1 }));

            // A SELECT changes nothing. SqlClient gives -1 for it, so it gets no entry.
            Assert.Equal(AllRows - 1, await connection.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM {_table}"));
        }

        // ExecuteScalar of the guard reads the number of changed rows from the reader after the reader closed.
        Assert.Equal(
            [
                $"affected: up to 1 from {DeleteShape}",
                $"affected: up to 1 from {RenameOutputShape}",
                $"affected: up to 10 from {RenameShape}",
            ],
            Entries().Where(entry => entry.StartsWith("affected:", StringComparison.Ordinal)));
    });

    [RealDatabaseTheory(RealDatabaseTests.SqlServerVariable)]
    [MemberData(nameof(Ways))]
    public Task Enforce_mode_lets_every_number_up_to_the_limit_pass_and_blocks_a_higher_one(string way) => WithTable(async () =>
    {
        var shape = ShapeOf(way);
        WriteProfile($"sql: {shape}", $"affected: up to 10 from {shape}");

        await using var api = await AdoApi.StartAsync(GuardMode.Enforce, ProfilePath);
        using (api.BeginJob())
        {
            await using var connection = new SqlConnection(ConnectionString).WithBehaviorLock(api.Services);
            await connection.OpenAsync();

            Assert.Equal(10, await Run(connection, way, 10));
            var exception = await Assert.ThrowsAsync<GuardViolationException>(() => Run(connection, way, 11));
            Assert.Equal(ResourceAccess.Affected(shape, 100), exception.Violation.Access);
        }

        Assert.Single(api.Violations.Items);
    });

    [RealDatabaseTheory(RealDatabaseTests.SqlServerVariable)]
    [InlineData(true)]
    [InlineData(false)]
    public Task A_blocked_write_is_undone_only_in_a_transaction_of_the_app(bool inTransaction) => WithTable(async () =>
    {
        WriteProfile($"sql: {DeleteShape}", $"affected: up to 1 from {DeleteShape}");

        await using var api = await AdoApi.StartAsync(GuardMode.Enforce, ProfilePath);
        using (api.BeginJob())
        {
            await using var connection = new SqlConnection(ConnectionString).WithBehaviorLock(api.Services);
            await connection.OpenAsync();
            await using var transaction = inTransaction ? await connection.BeginTransactionAsync() : null;

            await Assert.ThrowsAsync<GuardViolationException>(() => connection.ExecuteAsync(Delete, new { max = 5 }, transaction));

            // The app does not commit after the exception, so the transaction is rolled back when it is disposed.
        }

        // Without a transaction the five rows were deleted before the number was known.
        Assert.Equal(inTransaction ? AllRows : AllRows - 5, await Count("1 = 1"));
    });

    [RealDatabaseFact(RealDatabaseTests.SqlServerVariable)]
    public Task A_command_with_set_nocount_on_gives_no_number_and_so_no_entry() => WithTable(async () =>
    {
        await using (var learning = await AdoApi.StartAsync(GuardMode.Learn, ProfilePath))
        using (learning.BeginJob())
        {
            await using var connection = new SqlConnection(ConnectionString).WithBehaviorLock(learning.Services);
            await connection.OpenAsync();

            // SqlClient gives -1 when no statement of the command gave a number.
            Assert.Equal(-1, await connection.ExecuteAsync($"SET NOCOUNT ON; {Rename}", new { max = 3 }));
        }

        Assert.DoesNotContain(Entries(), entry => entry.StartsWith("affected:", StringComparison.Ordinal));
    });

    [RealDatabaseFact(RealDatabaseTests.SqlServerVariable)]
    public Task After_set_nocount_on_a_later_write_on_the_same_connection_has_no_limit() => WithTable(async () =>
    {
        WriteProfile("sql: SET NOCOUNT ON", $"sql: {RenameShape}", $"affected: up to 1 from {RenameShape}");

        await using var api = await AdoApi.StartAsync(GuardMode.Enforce, ProfilePath);
        using (api.BeginJob())
        {
            await using var connection = new SqlConnection(ConnectionString).WithBehaviorLock(api.Services);
            await connection.OpenAsync();
            await connection.ExecuteAsync("SET NOCOUNT ON");

            // The setting stays on the session. So the UPDATE gives -1, and the guard cannot check its limit.
            Assert.Equal(-1, await connection.ExecuteAsync(Rename, new { max = AllRows }));
        }

        Assert.Empty(api.Violations.Items);
    });

    // The commands with a reader need a result, so they return the ids of the changed rows.
    private string ShapeOf(string way) =>
        way is "ExecuteScalar" or "ExecuteScalarAsync" or "Dapper Query" ? RenameOutputShape : RenameShape;

    /// <summary>Runs the rename for the ids up to <paramref name="max"/> in the given way. Returns the number of changed rows.</summary>
    private async Task<int> Run(DbConnection connection, string way, int max)
    {
        if (way == "Dapper Query")
        {
            return (await connection.QueryAsync<int>(RenameOutput, new { max })).Count();
        }

        await using var command = connection.CreateCommand();
        command.CommandText = ShapeOf(way) == RenameShape ? Rename : RenameOutput;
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
                // OUTPUT gives the rows in no fixed order, so the value is one of the changed ids.
                Assert.InRange(Assert.IsType<int>(command.ExecuteScalar()), 1, max);
                return max;
            case "ExecuteScalarAsync":
                Assert.InRange(Assert.IsType<int>(await command.ExecuteScalarAsync()), 1, max);
                return max;
            default:
                throw new ArgumentOutOfRangeException(nameof(way), way, null);
        }
    }

    private IReadOnlyList<string> Shape(string sql) => _normalizer.Normalize(sql, SqlDialect.SqlServer);

    /// <summary>Creates the table, runs the test, and drops the table, also when the test fails.</summary>
    private async Task WithTable(Func<Task> test)
    {
        await using (var connection = new SqlConnection(ConnectionString))
        {
            await connection.ExecuteAsync(
                $"CREATE TABLE {_table} (Id INT IDENTITY PRIMARY KEY, Name NVARCHAR(50) NOT NULL, [it's] INT NOT NULL, [a]]' OR 1=1 --] INT NOT NULL)");

            // One command per row, so the ids are 1 to 20 in this order.
            var rows = Enumerable.Range(1, AllRows).Select(i => new
            {
                Name = i switch { 1 => "alice", 2 => "bob", 3 => "carol", _ => $"name {i}" },
                Tens = i * 10,
                Number = i,
            });
            await connection.ExecuteAsync($"INSERT INTO {_table} (Name, [it's], [a]]' OR 1=1 --]) VALUES (@Name, @Tens, @Number)", rows);
        }

        try
        {
            await test();
        }
        finally
        {
            await using var connection = new SqlConnection(ConnectionString);
            await connection.ExecuteAsync($"DROP TABLE {_table}");
        }
    }

    /// <summary>Runs a query without the guard and returns the first column of each row as text.</summary>
    private static async Task<List<string>> Names(string sql, params SqlParameter[] parameters)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddRange(parameters);

        var names = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }

    /// <summary>Runs a query without the guard and returns the first column of the first row.</summary>
    private static async Task<object?> Scalar(string sql)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        return await command.ExecuteScalarAsync();
    }

    private async Task<int> Count(string condition)
    {
        await using var connection = new SqlConnection(ConnectionString);
        return await connection.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM {_table} WHERE {condition}");
    }

    private void WriteProfile(params string[] entries) =>
        File.WriteAllText(ProfilePath, JsonSerializer.Serialize(new Dictionary<string, string[]> { [AdoApi.Job] = entries }));

    private string[] Entries() => ReadProfile()[AdoApi.Job];

    private Dictionary<string, string[]> ReadProfile() =>
        JsonSerializer.Deserialize<Dictionary<string, string[]>>(File.ReadAllText(ProfilePath))!;
}
