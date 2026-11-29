using System.Data;
using System.Data.Common;
using System.Text.Json;
using Dapper;
using MySqlConnector;
using Npgsql;

namespace BehaviorLock.Tests;

/// <summary>A fact that only runs when the environment variable holds a connection string.</summary>
public sealed class RealDatabaseFactAttribute : FactAttribute
{
    public RealDatabaseFactAttribute(string variable)
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(variable)))
        {
            Skip = $"Set {variable} to a connection string to run this test. See docs/development.md.";
        }
    }
}

/// <summary>
/// Runs Dapper and plain ADO.NET on a guarded connection of the real drivers for PostgreSQL and MySQL.
/// A guarded connection is not the connection type of the driver, so these tests show that the drivers
/// work with it: parameters, arrays, readers, transactions and data sources.
/// Each test records its legal commands in Learn mode and runs them again in Enforce mode.
/// </summary>
public sealed class RealDatabaseAdoNetTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("behaviorlock-").FullName;

    // A table of its own for each run: the test runs for two target frameworks, maybe at the same time.
    private readonly string _table = $"guarded_{Guid.NewGuid():N}";

    private string ProfilePath => Path.Combine(_directory, "behavior.lock.json");

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [RealDatabaseFact(RealDatabaseTests.PostgresVariable)]
    public async Task Npgsql_works_on_a_guarded_connection()
    {
        var connectionString = Environment.GetEnvironmentVariable(RealDatabaseTests.PostgresVariable)!;
        await using var setup = new NpgsqlConnection(connectionString);
        await CreateTable(setup);

        try
        {
            await using (var learning = await AdoApi.StartAsync(GuardMode.Learn, ProfilePath))
            {
                using var job = learning.BeginJob();
                await using var connection = new NpgsqlConnection(connectionString).WithBehaviorLock(learning.Services);

                // Dapper knows Npgsql by this name; see GuardedDbConnection.
                Assert.Equal(nameof(NpgsqlConnection), connection.GetType().Name);
                await LegalCommands(connection);
            }

            await using var api = await AdoApi.StartAsync(GuardMode.Enforce, ProfilePath);
            using (api.BeginJob())
            {
                await using var source = NpgsqlDataSource.Create(connectionString).WithBehaviorLock(api.Services);
                await using var connection = await source.OpenConnectionAsync();
                await LegalCommands(connection);

                // The driver gives the dialect. So a dollar-quoted string is a string, and the shape is the legal one.
                Assert.Equal(["bob"], await connection.QueryAsync<string>($"SELECT Name FROM {_table} WHERE Name = $$bob$$"));

                await Assert.ThrowsAsync<GuardViolationException>(() =>
                    connection.QueryAsync<string>($"SELECT Name FROM {_table} WHERE Name = 'x' OR '1'='1'"));
            }

            Assert.Single(api.Violations.Items);
            Assert.Equal(["Npgsql"], RecordedDatabases());
        }
        finally
        {
            await setup.ExecuteAsync($"DROP TABLE {_table}");
        }

        async Task LegalCommands(DbConnection connection)
        {
            Assert.Equal(["alice"], await connection.QueryAsync<string>($"SELECT Name FROM {_table} WHERE Name = 'alice'"));

            // An array as one parameter, by its position. The parameter is the parameter of the driver.
            if (connection.State != ConnectionState.Open)
            {
                await connection.OpenAsync();
            }

            await using (var command = connection.CreateCommand())
            {
                command.CommandText = $"SELECT Name FROM {_table} WHERE Id = ANY($1) ORDER BY Id";
                var ids = command.CreateParameter();
                ids.Value = new[] { 1, 3 };
                command.Parameters.Add(ids);
                Assert.IsType<NpgsqlParameter>(ids);

                var names = new List<string>();
                await using var reader = await command.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    names.Add(reader.GetFieldValue<string>(0));
                }

                Assert.Equal(["alice", "carol"], names);
            }

            await using var transaction = await connection.BeginTransactionAsync();
            Assert.Equal(1, await transaction.Connection!.ExecuteAsync(
                $"UPDATE {_table} SET Name = 'bobby' WHERE Id = 2", transaction: transaction));
            await transaction.RollbackAsync();
        }
    }

    [RealDatabaseFact(RealDatabaseTests.MySqlVariable)]
    public async Task MySqlConnector_works_on_a_guarded_connection()
    {
        var connectionString = Environment.GetEnvironmentVariable(RealDatabaseTests.MySqlVariable)!;
        await using var setup = new MySqlConnection(connectionString);
        await CreateTable(setup);

        try
        {
            await using (var learning = await AdoApi.StartAsync(GuardMode.Learn, ProfilePath))
            {
                using var job = learning.BeginJob();
                await using var connection = new MySqlConnection(connectionString).WithBehaviorLock(learning.Services);
                await LegalCommands(connection);
            }

            await using var api = await AdoApi.StartAsync(GuardMode.Enforce, ProfilePath);
            using (api.BeginJob())
            {
                await using var connection = new MySqlConnection(connectionString).WithBehaviorLock(api.Services);
                await LegalCommands(connection);

                // The driver gives the dialect. So # starts a comment, and the string in front of it is still
                // reduced: the shape is the recorded one. Without a dialect the command would be kept as it is.
                Assert.Equal(1, await connection.ExecuteScalarAsync<long>($"SELECT COUNT(*) FROM {_table} WHERE Name = 'bob' # count"));

                await Assert.ThrowsAsync<GuardViolationException>(() =>
                    connection.ExecuteScalarAsync<long>($"SELECT COUNT(*) FROM {_table} WHERE Name = 'x' OR '1'='1'"));
            }

            Assert.Single(api.Violations.Items);
            Assert.Equal(["MySqlConnector"], RecordedDatabases());
        }
        finally
        {
            await setup.ExecuteAsync($"DROP TABLE {_table}");
        }

        async Task LegalCommands(DbConnection connection)
        {
            // Dapper writes this list as one parameter per value.
            Assert.Equal(
                ["alice", "carol"],
                await connection.QueryAsync<string>($"SELECT Name FROM {_table} WHERE Id IN @ids ORDER BY Id", new { ids = new[] { 1, 3 } }));
            Assert.Equal(1, await connection.ExecuteScalarAsync<long>($"SELECT COUNT(*) FROM {_table} WHERE Name = 'alice' # count"));

            // Dapper opened and closed the connection for each command above. A transaction needs it open.
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            Assert.Equal(1, await transaction.Connection!.ExecuteAsync(
                $"UPDATE {_table} SET Name = @name WHERE Id = @id", new { id = 2, name = "bobby" }, transaction));
            await transaction.RollbackAsync();
        }
    }

    private async Task CreateTable(DbConnection connection)
    {
        await connection.ExecuteAsync($"CREATE TABLE {_table} (Id INT, Name VARCHAR(50))");
        await connection.ExecuteAsync($"INSERT INTO {_table} VALUES (1, 'alice'), (2, 'bob'), (3, 'carol')");
    }

    private string[] RecordedDatabases() =>
        JsonSerializer.Deserialize<Dictionary<string, string[]>>(File.ReadAllText(ProfilePath))!["$database"];
}
