using System.Data.Common;
using Dapper;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BehaviorLock.Tests;

/// <summary>A row of the table <c>Products</c>, as Dapper reads it.</summary>
public sealed record AdoProduct(long Id, string Name, double Price);

/// <summary>
/// A small shop API without EF Core: its endpoints use Dapper and plain ADO.NET on a guarded connection.
/// The two search endpoints put the search text into the SQL, so they have an injection weakness.
/// The database is a private SQLite database in memory.
/// </summary>
public sealed class AdoApi : IAsyncDisposable
{
    /// <summary>The key of the scope that <see cref="BeginJob"/> opens.</summary>
    public const string Job = "job report";

    private readonly string _connectionString = $"Data Source=ado-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
    private readonly SqliteConnection _keepAlive;
    private readonly WebApplication _app;

    private AdoApi(GuardMode mode, string profilePath, Action<BehaviorLockOptions>? configure)
    {
        // A shared in-memory database lives as long as one connection is open.
        _keepAlive = new SqliteConnection(_connectionString);
        _keepAlive.Open();
        _keepAlive.Execute(
            """
            CREATE TABLE Products (Id INTEGER PRIMARY KEY, Name TEXT NOT NULL, Price REAL NOT NULL);
            CREATE TABLE Users (Id INTEGER PRIMARY KEY, Email TEXT NOT NULL, Password TEXT NOT NULL);
            INSERT INTO Products (Name, Price) VALUES ('Laptop', 900), ('Lamp', 20);
            INSERT INTO Users (Email, Password) VALUES ('alice@example.com', 'secret-a'), ('bob@example.com', 'secret-b');
            """);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(Logs);
        builder.Services.AddBehaviorLock(options =>
        {
            options.Mode = mode;
            options.ProfilePath = profilePath;
            configure?.Invoke(options);
        });
        builder.Services.AddSingleton<IViolationSink>(Violations);

        // The guarded connection takes the place of the connection of the driver.
        builder.Services.AddScoped<DbConnection>(services =>
            new SqliteConnection(_connectionString).WithBehaviorLock(services));
        builder.Services.AddSingleton<DbDataSource>(services =>
            SqliteFactory.Instance.CreateDataSource(_connectionString).WithBehaviorLock(services));

        _app = builder.Build();
        _app.UseBehaviorLock();
        MapEndpoints(_app);
    }

    public HttpClient Client { get; private set; } = null!;

    public CollectingSink Violations { get; } = new();

    /// <summary>The warnings and errors of the guard.</summary>
    public CollectingLogs Logs { get; } = new();

    public IServiceProvider Services => _app.Services;

    public string ConnectionString => _connectionString;

    /// <summary>Starts the API. The profile file must exist, except in Learn mode.</summary>
    public static async Task<AdoApi> StartAsync(
        GuardMode mode, string profilePath, Action<BehaviorLockOptions>? configure = null)
    {
        var api = new AdoApi(mode, profilePath, configure);
        await api._app.StartAsync();
        api.Client = api._app.GetTestClient();
        return api;
    }

    /// <summary>Opens a guard scope, for a test that uses a connection without a request.</summary>
    public IDisposable BeginJob() => Services.GetRequiredService<GuardScopes>().Begin(Job);

    /// <summary>A new guarded connection that the test owns.</summary>
    public DbConnection CreateConnection() => new SqliteConnection(_connectionString).WithBehaviorLock(Services);

    /// <summary>Adds products with the name <c>Cable 1</c> and so on. The guard does not see it.</summary>
    public void AddProducts(int count)
    {
        for (var i = 1; i <= count; i++)
        {
            _keepAlive.Execute("INSERT INTO Products (Name, Price) VALUES (@name, 5)", new { name = $"Cable {i}" });
        }
    }

    /// <summary>Reads one number from the database. The guard does not see it.</summary>
    public long Scalar(string sql) => _keepAlive.ExecuteScalar<long>(sql);

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
        _keepAlive.Dispose();
    }

    private static void MapEndpoints(WebApplication app)
    {
        // Weakness: the search text is part of the SQL.
        app.MapGet("/dapper/search", async (string name, DbConnection db) =>
            await db.QueryAsync<AdoProduct>($"SELECT Id, Name, Price FROM Products WHERE Name LIKE '{name}%'"));

        // The same weakness with plain ADO.NET.
        app.MapGet("/ado/search", async (string name, DbConnection db) =>
        {
            await db.OpenAsync();
            await using var command = db.CreateCommand();
            command.CommandText = $"SELECT Id, Name, Price FROM Products WHERE Name LIKE '{name}%'";

            var products = new List<AdoProduct>();
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                products.Add(new AdoProduct(reader.GetInt64(0), reader.GetString(1), reader.GetDouble(2)));
            }

            return products;
        });

        app.MapGet("/dapper/products/{id:long}", async (long id, DbConnection db) =>
            await db.QuerySingleOrDefaultAsync<AdoProduct>("SELECT Id, Name, Price FROM Products WHERE Id = @id", new { id }));

        // Dapper writes the list as one parameter per value.
        app.MapGet("/dapper/products", async (string ids, DbConnection db) =>
            await db.QueryAsync<AdoProduct>(
                "SELECT Id, Name, Price FROM Products WHERE Id IN @ids",
                new { ids = ids.Split(',').Select(long.Parse) }));

        app.MapGet("/dapper/count", async (DbConnection db) =>
            await db.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM Products"));

        // The commands run on the connection of the transaction, as much code with Dapper does it.
        app.MapPost("/dapper/products/{id:long}/name", async (long id, string name, DbConnection db) =>
        {
            await db.OpenAsync();
            await using var transaction = await db.BeginTransactionAsync();
            var changed = await transaction.Connection!.ExecuteAsync(
                "UPDATE Products SET Name = @name WHERE Id = @id", new { id, name }, transaction);
            await transaction.CommitAsync();
            return changed;
        });

        // Weakness: the caller chooses the filter, so one request can change every product with the legal shape.
        app.MapPost("/dapper/products/discount", async (string name, DbConnection db) =>
            await db.ExecuteAsync("UPDATE Products SET Price = Price / 2 WHERE Name LIKE @name", new { name }));

        app.MapGet("/source/count", async (DbDataSource source) =>
        {
            await using var command = source.CreateCommand("SELECT COUNT(*) FROM Users");
            return (long)(await command.ExecuteScalarAsync())!;
        });
    }
}

/// <summary>Records the profile of <see cref="AdoApi"/> once for all tests of a class.</summary>
public sealed class AdoProfile : IAsyncLifetime
{
    private readonly string _directory = Directory.CreateTempSubdirectory("behaviorlock-").FullName;

    /// <summary>The recorded profile. A test must not start the API in Learn mode with this path.</summary>
    public string Path => System.IO.Path.Combine(_directory, "behavior.lock.json");

    public async Task InitializeAsync()
    {
        await using var api = await AdoApi.StartAsync(GuardMode.Learn, Path);
        foreach (var url in LegalUrls)
        {
            (await api.Client.GetAsync(url)).EnsureSuccessStatusCode();
        }

        (await api.Client.PostAsync("/dapper/products/2/name?name=Lamp", null)).EnsureSuccessStatusCode();
        (await api.Client.PostAsync("/dapper/products/discount?name=Lap%25", null)).EnsureSuccessStatusCode();
    }

    public Task DisposeAsync()
    {
        Directory.Delete(_directory, recursive: true);
        return Task.CompletedTask;
    }

    /// <summary>One legal GET request per legal path.</summary>
    public static readonly string[] LegalUrls =
    [
        "/dapper/search?name=Lap",
        "/ado/search?name=Lap",
        "/dapper/products/1",
        "/dapper/products?ids=1,2",
        "/dapper/count",
        "/source/count",
    ];
}
