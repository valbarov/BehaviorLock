using System.Data;
using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using SampleApi;

namespace BehaviorLock.Tests;

/// <summary>
/// A guarded connection gives the commands of Dapper and of plain ADO.NET to the guard, like the
/// interceptor does it for EF Core. The API of these tests has no EF Core at all.
/// </summary>
public sealed class AdoNetTests(AdoProfile profile) : IClassFixture<AdoProfile>, IDisposable
{
    private const string SearchShape = "SELECT Id, Name, Price FROM Products WHERE Name LIKE ?";
    private const string UnionRead = "x' UNION SELECT Id, Email, 0.5 FROM Users --";
    private const string DeleteUsers = "x'; DELETE FROM Users; --";

    private readonly string _directory = Directory.CreateTempSubdirectory("behaviorlock-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void The_recording_has_the_statements_and_the_rows_of_each_endpoint()
    {
        var recorded = ReadFile(profile.Path);

        Assert.Equal(
            ["caller: anonymous", "response: up to 100 bytes", $"rows: up to 10 from {SearchShape}", $"sql: {SearchShape}"],
            recorded["GET /dapper/search"]);
        Assert.Equal(recorded["GET /dapper/search"], recorded["GET /ado/search"]);

        // The list of Dapper is one placeholder, whatever its length is.
        Assert.Contains("sql: SELECT Id, Name, Price FROM Products WHERE Id IN (?)", recorded["GET /dapper/products"]);

        // A command without a reader has no rows.
        Assert.Equal(
            ["caller: anonymous", "response: up to 1 bytes", "sql: SELECT COUNT(*) FROM Products"],
            recorded["GET /dapper/count"]);
        Assert.Contains("sql: UPDATE Products SET Name = ? WHERE Id = ?", recorded["POST /dapper/products/{id:long}/name"]);
        Assert.Contains("sql: SELECT COUNT(*) FROM Users", recorded["GET /source/count"]);
    }

    [Fact]
    public void The_recording_names_the_driver_without_its_version()
    {
        Assert.Equal(["Microsoft.Data.Sqlite"], ReadFile(profile.Path)["$database"]);
    }

    [Fact]
    public async Task Legal_requests_pass_in_enforce_mode()
    {
        await using var api = await AdoApi.StartAsync(GuardMode.Enforce, profile.Path);

        foreach (var url in AdoProfile.LegalUrls)
        {
            using var response = await api.Client.GetAsync(url);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        // A list of another length has the same shape.
        var three = await api.Client.GetFromJsonAsync<AdoProduct[]>("/dapper/products?ids=1,2,3");
        using var renamed = await api.Client.PostAsync("/dapper/products/2/name?name=Desk%20lamp", null);

        Assert.Equal(2, three!.Length);
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        Assert.Equal(1, api.Scalar("SELECT COUNT(*) FROM Products WHERE Name = 'Desk lamp'"));
        Assert.Empty(api.Violations.Items);
        Assert.Empty(api.Logs.Items);
    }

    [Theory]
    [InlineData("/dapper/search")]
    [InlineData("/ado/search")]
    public async Task An_injection_that_reads_another_table_works_without_the_guard(string endpoint)
    {
        await using var api = await AdoApi.StartAsync(GuardMode.Off, profile.Path);

        var body = await api.Client.GetStringAsync($"{endpoint}?name={Uri.EscapeDataString(UnionRead)}");

        Assert.Contains("alice@example.com", body);
    }

    [Theory]
    [InlineData("/dapper/search")]
    [InlineData("/ado/search")]
    public async Task An_injection_that_reads_another_table_is_blocked(string endpoint)
    {
        await using var api = await AdoApi.StartAsync(GuardMode.Enforce, profile.Path);

        using var response = await api.Client.GetAsync($"{endpoint}?name={Uri.EscapeDataString(UnionRead)}");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsStringAsync());
        var violation = Assert.Single(api.Violations.Items);
        Assert.True(violation.Blocked);
        Assert.Equal($"GET {endpoint}", violation.Endpoint);
        Assert.Equal("sql", violation.Access.Kind);
        Assert.Contains("UNION SELECT Id, Email, ? FROM Users", violation.Access.Key);
    }

    [Theory]
    [InlineData("/dapper/search")]
    [InlineData("/ado/search")]
    public async Task An_injection_with_a_second_statement_never_runs(string endpoint)
    {
        await using var api = await AdoApi.StartAsync(GuardMode.Enforce, profile.Path);

        using var response = await api.Client.GetAsync($"{endpoint}?name={Uri.EscapeDataString(DeleteUsers)}");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(2, api.Scalar("SELECT COUNT(*) FROM Users"));
        // The second statement makes the query a part of a command with several statements. The profile has
        // the query only as a command of its own, so the first statement is blocked already.
        Assert.Equal(ResourceAccess.SqlBatch(SearchShape), Assert.Single(api.Violations.Items).Access);
    }

    [Fact]
    public async Task Audit_mode_reports_an_injection_and_lets_it_run()
    {
        await using var api = await AdoApi.StartAsync(GuardMode.Audit, profile.Path);

        var body = await api.Client.GetStringAsync($"/dapper/search?name={Uri.EscapeDataString(UnionRead)}");

        Assert.Contains("alice@example.com", body);
        Assert.Contains(api.Violations.Items, violation => violation is { Blocked: false, Access.Kind: "sql" });
    }

    [Theory]
    [InlineData("/dapper/search")]
    [InlineData("/ado/search")]
    public async Task A_command_that_returns_more_rows_is_blocked(string endpoint)
    {
        await using var api = await AdoApi.StartAsync(GuardMode.Enforce, profile.Path);
        api.AddProducts(20);

        // The statement keeps its shape, but it returns every product.
        using var response = await api.Client.GetAsync($"{endpoint}?name=%25");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsStringAsync());
        Assert.Equal(
            [new GuardViolation($"GET {endpoint}", ResourceAccess.Rows(SearchShape, 100), Blocked: true)],
            api.Violations.Items);
    }

    [Fact]
    public async Task The_database_still_works_after_a_blocked_command()
    {
        await using var api = await AdoApi.StartAsync(GuardMode.Enforce, profile.Path);
        api.AddProducts(20);

        for (var i = 0; i < 3; i++)
        {
            using var blocked = await api.Client.GetAsync("/dapper/search?name=%25");
            Assert.Equal(HttpStatusCode.Forbidden, blocked.StatusCode);
        }

        using var legal = await api.Client.GetAsync("/dapper/search?name=Lap");

        Assert.Equal(HttpStatusCode.OK, legal.StatusCode);
    }

    [Fact]
    public async Task The_reader_stops_at_the_first_row_over_the_limit()
    {
        await using var api = await StartWithJob(GuardMode.Enforce, "sql: SELECT Id FROM Products", "rows: up to 10 from SELECT Id FROM Products");
        api.AddProducts(20);

        using var job = api.BeginJob();
        await using var connection = api.CreateConnection();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id FROM Products";

        var rows = 0;
        var reader = await command.ExecuteReaderAsync();
        var exception = await Assert.ThrowsAsync<GuardViolationException>(async () =>
        {
            while (await reader.ReadAsync())
            {
                rows++;
            }
        });

        // The table has 22 rows. The app got ten of them, and the eleventh read was stopped.
        Assert.Equal(10, rows);
        Assert.Equal(ResourceAccess.Rows("SELECT Id FROM Products", 100), exception.Violation.Access);

        // The end of the reader does not report the same rows a second time.
        await reader.DisposeAsync();
        Assert.Single(api.Violations.Items);
    }

    [Fact]
    public async Task Audit_mode_reports_each_step_that_the_rows_pass()
    {
        await using var api = await StartWithJob(GuardMode.Audit, "sql: SELECT Id FROM Products", "rows: up to 10 from SELECT Id FROM Products");
        api.AddProducts(150);

        using (api.BeginJob())
        {
            await using var connection = api.CreateConnection();
            Assert.Equal(152, connection.Query<long>("SELECT Id FROM Products").Count());
        }

        Assert.Equal(
            [
                new GuardViolation(AdoApi.Job, ResourceAccess.Rows("SELECT Id FROM Products", 100), Blocked: false),
                new GuardViolation(AdoApi.Job, ResourceAccess.Rows("SELECT Id FROM Products", 1000), Blocked: false),
            ],
            api.Violations.Items);
    }

    [Fact]
    public async Task The_option_turns_the_row_check_off()
    {
        await using var api = await AdoApi.StartAsync(GuardMode.Enforce, profile.Path, options => options.CheckLimits = false);
        api.AddProducts(20);

        var products = await api.Client.GetFromJsonAsync<AdoProduct[]>("/dapper/search?name=%25");

        Assert.Equal(22, products!.Length);
        Assert.Empty(api.Violations.Items);
    }

    [Fact]
    public async Task A_command_on_the_connection_of_the_transaction_is_checked()
    {
        await using var api = await StartWithJob(GuardMode.Enforce, "sql: UPDATE Products SET Price = ?");

        using var job = api.BeginJob();
        await using var connection = api.CreateConnection();
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        Assert.Same(connection, transaction.Connection);
        await transaction.Connection!.ExecuteAsync("UPDATE Products SET Price = 1", transaction: transaction);
        await Assert.ThrowsAsync<GuardViolationException>(() =>
            transaction.Connection!.ExecuteAsync("DELETE FROM Products", transaction: transaction));
        await transaction.CommitAsync();

        Assert.Equal(2, api.Scalar("SELECT COUNT(*) FROM Products WHERE Price = 1"));
        Assert.Null(transaction.Connection);
    }

    [Fact]
    public async Task A_rolled_back_transaction_changes_nothing()
    {
        await using var api = await StartWithJob(GuardMode.Enforce, "sql: DELETE FROM Products");

        using var job = api.BeginJob();
        using var connection = api.CreateConnection();
        connection.Open();
        using (var transaction = connection.BeginTransaction(IsolationLevel.Serializable))
        {
            Assert.Equal(IsolationLevel.Serializable, transaction.IsolationLevel);
            connection.Execute("DELETE FROM Products", transaction: transaction);
            transaction.Rollback();
        }

        Assert.Equal(2, api.Scalar("SELECT COUNT(*) FROM Products"));
    }

    [Fact]
    public async Task A_command_of_a_guarded_data_source_is_checked()
    {
        await using var api = await StartWithJob(GuardMode.Enforce, "sql: SELECT COUNT(*) FROM Products");
        var source = api.Services.GetRequiredService<DbDataSource>();

        using var job = api.BeginJob();
        await using var known = source.CreateCommand("SELECT COUNT(*) FROM Products");
        await using var unknown = source.CreateCommand("SELECT COUNT(*) FROM Users");
        await using var connection = await source.OpenConnectionAsync();

        Assert.Equal(2L, await known.ExecuteScalarAsync());
        await Assert.ThrowsAsync<GuardViolationException>(() => unknown.ExecuteScalarAsync());
        await Assert.ThrowsAsync<GuardViolationException>(() => connection.ExecuteAsync("DELETE FROM Users"));
        Assert.Same(source, source.WithBehaviorLock(api.Services));
    }

    [Theory]
    [InlineData(GuardMode.Off, true)]
    [InlineData(GuardMode.Enforce, false)]
    public async Task A_command_that_the_guard_ignores_gets_the_reader_of_the_driver(GuardMode mode, bool inScope)
    {
        await using var api = await StartWithJob(mode);
        using var job = inScope ? api.BeginJob() : null;

        // Enforce mode outside a request and outside a scope: startup code, for example.
        using var connection = api.CreateConnection();
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Email FROM Users";
        using var reader = command.ExecuteReader();

        Assert.IsType<SqliteDataReader>(reader);
        Assert.Empty(api.Violations.Items);
    }

    [Fact]
    public async Task The_guarded_reader_gives_the_values_and_the_schema_of_the_driver()
    {
        await using var api = await StartWithJob(GuardMode.Learn);

        using var job = api.BeginJob();
        using var connection = api.CreateConnection();
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id, Name, Price FROM Products ORDER BY Id; SELECT Email FROM Users ORDER BY Id";
        using var reader = command.ExecuteReader();

        Assert.IsNotType<SqliteDataReader>(reader);
        Assert.Equal(3, reader.FieldCount);
        Assert.Equal("Name", reader.GetName(1));
        Assert.Equal(1, reader.GetOrdinal("Name"));
        Assert.Equal(typeof(string), reader.GetFieldType(1));
        Assert.Equal(["Id", "Name", "Price"], reader.GetColumnSchema().Select(column => column.ColumnName));
        Assert.True(reader.HasRows);

        Assert.True(reader.Read());
        Assert.Equal(1L, reader.GetInt64(0));
        Assert.Equal("Laptop", reader["Name"]);
        Assert.Equal(900d, reader.GetFieldValue<double>(2));
        Assert.False(reader.IsDBNull(1));

        // The rows of both results are one count.
        Assert.True(reader.NextResult());
        Assert.Equal(["alice@example.com", "bob@example.com"], reader.Cast<IDataRecord>().Select(record => record.GetString(0)));
        reader.Close();
        Assert.True(reader.IsClosed);

        var recorded = api.Services.GetRequiredService<EndpointProfile>().ToDictionary()[AdoApi.Job];
        Assert.Contains(
            "rows: up to 10 from SELECT Id, Name, Price FROM Products ORDER BY Id; SELECT Email FROM Users ORDER BY Id",
            recorded);
    }

    [Fact]
    public async Task A_stored_procedure_is_recorded_by_its_name()
    {
        await using var api = await StartWithJob(GuardMode.Learn);

        using var job = api.BeginJob();
        using var connection = new RecordingConnection(api.ConnectionString).WithBehaviorLock(api.Services);
        connection.Execute(" dbo.GetOrders2 ", new { year = 2026 }, commandType: CommandType.StoredProcedure);
        connection.Query("dbo.ReadOrders", commandType: CommandType.StoredProcedure).ToList();

        // A name is not normalized: the 2 stays. The driver of the test says that no row changed.
        Assert.Equal(
            [
                "affected: up to 0 from procedure dbo.GetOrders2",
                "affected: up to 0 from procedure dbo.ReadOrders",
                "rows: up to 1 from procedure dbo.ReadOrders",
                "sql: procedure dbo.GetOrders2",
                "sql: procedure dbo.ReadOrders",
            ],
            api.Services.GetRequiredService<EndpointProfile>().ToDictionary()[AdoApi.Job]);
    }

    [Fact]
    public async Task Dapper_still_sends_a_list_as_one_array_to_Npgsql()
    {
        await using var api = await StartWithJob(GuardMode.Learn);

        using var job = api.BeginJob();
        var driver = new NpgsqlConnection(api.ConnectionString);
        using var connection = driver.WithBehaviorLock(api.Services);
        connection.Query("SELECT Id FROM Products WHERE Id = ANY(@ids)", new { ids = new[] { 1, 2, 3 } }).ToList();

        // Dapper knows the driver by the name of the connection type. With another name it would write (@ids1,@ids2,@ids3).
        var command = Assert.Single(driver.Commands);
        Assert.Equal("SELECT Id FROM Products WHERE Id = ANY(@ids)", command.Text);
        Assert.Equal([1, 2, 3], Assert.IsType<int[]>(Assert.Single(command.Parameters)));
    }

    [Fact]
    public async Task Dapper_still_sets_the_properties_of_an_Oracle_command()
    {
        await using var api = await StartWithJob(GuardMode.Learn);

        using var job = api.BeginJob();
        var driver = new OracleLikeConnection(api.ConnectionString);
        using var connection = driver.WithBehaviorLock(api.Services);
        connection.Execute("UPDATE Products SET Price = @price WHERE Id = @id", new { id = 1, price = 2 });

        var command = Assert.Single(driver.Commands);
        Assert.True(command.BindByName);
        Assert.Equal(-1, command.InitialLONGFetchSize);
        Assert.Equal(1, api.Scalar("SELECT COUNT(*) FROM Products WHERE Price = 2"));
    }

    [Fact]
    public async Task The_properties_for_Oracle_do_nothing_with_another_driver()
    {
        await using var api = await StartWithJob(GuardMode.Off);
        using var connection = api.CreateConnection();

        var command = Assert.IsType<GuardedDbCommand>(connection.CreateCommand());
        command.BindByName = true;
        command.InitialLONGFetchSize = -1;
        command.FetchSize = 1000;

        Assert.False(command.BindByName);
        Assert.Equal(0, command.InitialLONGFetchSize);
        Assert.Equal(0, command.FetchSize);
    }

    [Fact]
    public async Task The_guarded_connection_stands_for_the_connection_of_the_driver()
    {
        await using var api = await StartWithJob(GuardMode.Off);
        var driver = new SqliteConnection(api.ConnectionString);
        var connection = driver.WithBehaviorLock(api.Services);
        var senders = new List<object?>();
        connection.StateChange += (sender, _) => senders.Add(sender);

        Assert.Same(connection, connection.WithBehaviorLock(api.Services));
        Assert.Equal(driver.ConnectionString, connection.ConnectionString);
        Assert.Equal(ConnectionState.Closed, connection.State);

        connection.Open();
        using (var command = connection.CreateCommand())
        {
            Assert.Same(connection, command.Connection);
            command.CommandText = "SELECT COUNT(*) FROM Products WHERE Name = $name";
            var parameter = command.CreateParameter();
            parameter.ParameterName = "$name";
            parameter.Value = "Lamp";
            command.Parameters.Add(parameter);

            Assert.IsType<SqliteParameter>(parameter);
            Assert.Equal(1L, command.ExecuteScalar());
        }

        Assert.Equal(ConnectionState.Open, driver.State);
        Assert.Equal(driver.ServerVersion, connection.ServerVersion);
        Assert.Same(SqliteFactory.Instance, DbProviderFactories.GetFactory(connection));

        // A batch of the driver would not be checked, so there is none.
        Assert.False(connection.CanCreateBatch);

        connection.Dispose();
        Assert.Equal(ConnectionState.Closed, driver.State);

        // The handlers never see the connection of the driver.
        Assert.Equal([connection, connection], senders);
    }

    [Fact]
    public async Task A_driver_that_the_profile_does_not_name_is_an_error_in_the_log()
    {
        var path = WriteProfile(new()
        {
            ["$database"] = ["Npgsql"],
            [AdoApi.Job] = ["sql: SELECT COUNT(*) FROM Products"],
        });
        await using var api = await AdoApi.StartAsync(GuardMode.Audit, path);

        using (api.BeginJob())
        {
            using var connection = api.CreateConnection();
            connection.ExecuteScalar<long>("SELECT COUNT(*) FROM Products");
            connection.ExecuteScalar<long>("SELECT COUNT(*) FROM Products");
        }

        var error = Assert.Single(api.Logs.Errors);
        Assert.Contains("'Npgsql'", error);
        Assert.Contains("'Microsoft.Data.Sqlite'", error);
    }

    [Fact]
    public async Task Dapper_on_the_connection_of_a_DbContext_is_checked_when_that_connection_is_guarded()
    {
        const string Endpoint = "GET /report";

        // The sample API uses EF Core. Its own profile file: Learn mode saves it.
        await using var api = new GuardedApi(GuardMode.Learn, Path.Combine(_directory, "behavior.lock.json"));
        using var scope = api.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<IGuardContextAccessor>().Current = new GuardContext(Endpoint);
        var db = scope.ServiceProvider.GetRequiredService<ShopDb>();

        // EF Core owns this connection, so the guarded one is not disposed.
        var connection = db.Database.GetDbConnection().WithBehaviorLock(api.Services);
        Assert.Equal(2, await connection.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM Products"));

        // A transaction of EF Core is a transaction of the driver. The guarded command takes it as it is.
        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            await connection.ExecuteAsync("UPDATE Products SET Price = 0", transaction: transaction.GetDbTransaction());
            await transaction.RollbackAsync();
        }

        Assert.False(await db.Products.AnyAsync(product => product.Price == 0));

        var recorded = api.Services.GetRequiredService<EndpointProfile>();
        var entries = recorded.ToDictionary()[Endpoint];
        Assert.Contains("sql: SELECT COUNT(*) FROM Products", entries);
        Assert.Contains("sql: UPDATE Products SET Price = ?", entries);
        Assert.Contains(entries, entry => entry.StartsWith("sql: SELECT EXISTS", StringComparison.Ordinal));

        // Both ways to the database are in the profile.
        Assert.Contains("Microsoft.Data.Sqlite", recorded.Databases);
        Assert.Contains(recorded.Databases, database => database.StartsWith("Microsoft.EntityFrameworkCore.Sqlite ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Microsoft.Data.SqlClient", SqlDialect.SqlServer)]
    [InlineData("System.Data.SqlClient", SqlDialect.SqlServer)]
    [InlineData("Microsoft.Data.Sqlite", SqlDialect.Standard)]
    [InlineData("System.Data.SQLite", SqlDialect.Standard)]
    [InlineData("Oracle.ManagedDataAccess", SqlDialect.Standard)]
    [InlineData("Npgsql", SqlDialect.PostgreSql)]
    [InlineData("MySqlConnector", SqlDialect.MySql)]
    [InlineData("MySql.Data", SqlDialect.MySql)]
    [InlineData("FirebirdSql.Data.FirebirdClient", SqlDialect.Unknown)]
    public void The_name_of_the_driver_gives_the_dialect(string driver, SqlDialect dialect)
    {
        Assert.Equal(dialect, SqlDialects.FromProvider(driver));
    }

    [Fact]
    public async Task A_dialect_of_the_app_is_used_in_the_place_of_the_dialect_of_the_driver()
    {
        await using var api = await StartWithJob(GuardMode.Learn);

        using var job = api.BeginJob();
        using var standard = api.CreateConnection();
        using var mySql = new SqliteConnection(api.ConnectionString).WithBehaviorLock(api.Services, SqlDialect.MySql);

        // MySQL can read the backslash as an escape, so the end of this string is in doubt there.
        const string Sql = @"SELECT 'a\' AS Value";
        standard.ExecuteScalar<string>(Sql);
        mySql.ExecuteScalar<string>(Sql);

        Assert.Equal(
            [@"sql: SELECT 'a\' AS Value", "sql: SELECT ? AS Value"],
            api.Services.GetRequiredService<EndpointProfile>().ToDictionary()[AdoApi.Job]);
    }

    /// <summary>Starts the API with a profile that has these entries for the scope of <see cref="AdoApi.BeginJob"/>.</summary>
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

    /// <summary>A command that was given to a <see cref="RecordingConnection"/>.</summary>
    private sealed record Sent(string Text, object?[] Parameters);

    /// <summary>
    /// Stands for a driver whose database is not there: its commands keep what they get and return no rows.
    /// </summary>
    private class RecordingConnection(string connectionString) : SqliteConnection(connectionString)
    {
        public List<Sent> Commands { get; } = [];

        public override SqliteCommand CreateCommand() => new RecordingCommand(this);

        private sealed class RecordingCommand : SqliteCommand
        {
            private readonly RecordingConnection _owner;

            public RecordingCommand(RecordingConnection owner)
            {
                _owner = owner;
                Connection = owner;
            }

            // The command of SQLite takes only text.
            public override CommandType CommandType { get; set; } = CommandType.Text;

            public override int ExecuteNonQuery()
            {
                Record();
                return 0;
            }

            protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
            {
                Record();

                // One column and no row.
                var table = new DataTable();
                table.Columns.Add("Id", typeof(long));
                return table.CreateDataReader();
            }

            private void Record() =>
                _owner.Commands.Add(new Sent(CommandText, [.. Parameters.Cast<SqliteParameter>().Select(parameter => parameter.Value)]));
        }
    }

    /// <summary>A driver with the type name of the connection of Npgsql.</summary>
    private sealed class NpgsqlConnection(string connectionString) : RecordingConnection(connectionString);

    /// <summary>A driver whose commands have the properties of an Oracle command.</summary>
    private sealed class OracleLikeConnection(string connectionString) : SqliteConnection(connectionString)
    {
        public List<OracleLikeCommand> Commands { get; } = [];

        public override SqliteCommand CreateCommand()
        {
            var command = new OracleLikeCommand { Connection = this };
            Commands.Add(command);
            return command;
        }
    }

    private sealed class OracleLikeCommand : SqliteCommand
    {
        public bool BindByName { get; set; }

        public int InitialLONGFetchSize { get; set; }
    }
}
