using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BehaviorLock.Tests;

/// <summary>A row of the table of <see cref="SqlServerShopDb"/>.</summary>
public sealed class SqlServerProduct
{
    public int Id { get; set; }

    public string Name { get; set; } = "";

    public int Price { get; set; }
}

/// <summary>A context for the EF Core provider of SQL Server, with one table.</summary>
public sealed class SqlServerShopDb(DbContextOptions<SqlServerShopDb> options) : DbContext(options)
{
    /// <summary>
    /// The table of this test run. EF Core keeps one model per context type, so the name is the same for the
    /// whole process. The run for the other target framework is another process with another name.
    /// </summary>
    public static readonly string Table = $"guarded_{Guid.NewGuid():N}";

    public DbSet<SqlServerProduct> Products => Set<SqlServerProduct>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        modelBuilder.Entity<SqlServerProduct>().ToTable(Table);
}

/// <summary>
/// Runs the guard with the EF Core provider of SQL Server against a real SQL Server: what EF Core sends for
/// <c>SaveChanges</c>, <c>ExecuteUpdate</c> and <c>ExecuteDelete</c>, how the recorded shapes match later
/// commands, and what the number of changed rows is.
/// <para>
/// EF Core sends the same <c>SaveChanges</c> text with EF Core 10 and 11. EF Core 11 also starts
/// <c>ExecuteUpdate</c> and <c>ExecuteDelete</c> with <c>SET NOCOUNT OFF</c>, so the tests do not compare these
/// shapes word for word.
/// </para>
/// </summary>
public sealed class RealDatabaseSqlServerEfCoreTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("behaviorlock-").FullName;

    private static string ConnectionString => Environment.GetEnvironmentVariable(RealDatabaseTests.SqlServerVariable)!;

    private static string Table => SqlServerShopDb.Table;

    private string ProfilePath => Path.Combine(_directory, "behavior.lock.json");

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [RealDatabaseFact(RealDatabaseTests.SqlServerVariable)]
    public Task A_save_of_one_row_is_one_insert_that_gives_no_number_of_changed_rows() => WithTable(async () =>
    {
        await using (var learning = await SqlServerShop.StartAsync(GuardMode.Learn, ProfilePath))
        {
            Assert.Equal(1, await learning.InJob(db => Add(db, 1)));
        }

        var entries = Entries();
        Assert.Contains("sql-batch: SET IMPLICIT_TRANSACTIONS OFF", entries);
        Assert.Contains("sql-batch: SET NOCOUNT ON", entries);
        Assert.Contains($"sql-batch: INSERT INTO [{Table}] ([Name], [Price]) OUTPUT INSERTED.[Id] VALUES (?)", entries);

        // With SET NOCOUNT ON, SQL Server gives -1. So the guard records no limit for the changed rows.
        Assert.DoesNotContain(entries, entry => entry.StartsWith("affected:", StringComparison.Ordinal));
        Assert.Equal(["Microsoft.EntityFrameworkCore.SqlServer"], ReadProfile()["$database"].Select(database => database.Split(' ')[0]));

        await using var api = await SqlServerShop.StartAsync(GuardMode.Enforce, ProfilePath);
        Assert.Equal(1, await api.InJob(db => Add(db, 1)));

        Assert.Empty(api.Violations.Items);
        Assert.Equal(2, await Count("1 = 1"));
    });

    /// <summary>
    /// This test shows a problem, not the wanted behavior. EF Core inserts two or more rows with one <c>MERGE</c>.
    /// Each row of its <c>VALUES</c> list ends with the position of the row as a number, for example
    /// <c>(@p0, @p1, 0)</c>. So the list is not a list of parameters, and each number of rows gives its own shape.
    /// A legal save with another number of new rows than in the recording is blocked.
    /// </summary>
    [RealDatabaseTheory(RealDatabaseTests.SqlServerVariable)]
    [InlineData(2, 3)]
    [InlineData(3, 2)]
    [InlineData(5, 7)]
    public Task A_save_with_another_number_of_new_rows_is_blocked_because_the_merge_has_the_number_in_its_shape(
        int recorded, int later) => WithTable(async () =>
    {
        await using (var learning = await SqlServerShop.StartAsync(GuardMode.Learn, ProfilePath))
        {
            Assert.Equal(recorded, await learning.InJob(db => Add(db, recorded)));
        }

        var merge = Assert.Single(Entries(), entry => entry.StartsWith($"sql-batch: MERGE [{Table}]", StringComparison.Ordinal));
        Assert.Equal(recorded, Regex.Count(merge, @"\(\?, \?, \?\)"));

        await using var api = await SqlServerShop.StartAsync(GuardMode.Enforce, ProfilePath);
        Assert.Equal(recorded, await api.InJob(db => Add(db, recorded)));
        var violation = await Blocked(() => api.InJob(db => Add(db, later)));

        Assert.Equal(ResourceAccess.SqlBatchKind, violation.Access.Kind);
        Assert.StartsWith($"MERGE [{Table}]", violation.Access.Key, StringComparison.Ordinal);
        Assert.Equal(later, Regex.Count(violation.Access.Key, @"\(\?, \?, \?\)"));

        // The guard checks the statements before the command runs, so no row of the blocked save is in the table.
        Assert.Equal(2 * recorded, await Count("1 = 1"));
    });

    [RealDatabaseFact(RealDatabaseTests.SqlServerVariable)]
    public Task A_save_with_an_update_and_an_insert_runs_in_a_transaction_so_a_blocked_one_is_undone() => WithTable(async () =>
    {
        await Seed(1);
        await using (var learning = await SqlServerShop.StartAsync(GuardMode.Learn, ProfilePath))
        {
            await learning.InJob(db => UpdateAndAdd(db, price: 2, name: "Desk"));
        }

        // EF Core sends the UPDATE and the INSERT as one command, and in a transaction. With SET NOCOUNT ON the
        // command gives no number of changed rows, so the test uses its row limit: 0 makes any row too many.
        SetRowLimitToZero(entry => entry.Contains("UPDATE [", StringComparison.Ordinal) && entry.Contains("INSERT INTO [", StringComparison.Ordinal));

        await using var api = await SqlServerShop.StartAsync(GuardMode.Enforce, ProfilePath);
        var violation = await Blocked(() => api.InJob(db => UpdateAndAdd(db, price: 3, name: "Chair")));
        Assert.Equal("rows", violation.Access.Kind);

        // The guard throws after the command ran, before EF Core commits. EF Core rolls the transaction back.
        Assert.Equal(2, await Scalar($"SELECT Price FROM {Table} WHERE Name = 'Cable 1'"));
        Assert.Equal(0, await Count("Name = 'Chair'"));
    });

    [RealDatabaseFact(RealDatabaseTests.SqlServerVariable)]
    public Task A_blocked_save_of_one_row_is_committed_already() => WithTable(async () =>
    {
        await using (var learning = await SqlServerShop.StartAsync(GuardMode.Learn, ProfilePath))
        {
            await learning.InJob(db => Add(db, 1));
        }

        SetRowLimitToZero(entry => entry.Contains("INSERT INTO [", StringComparison.Ordinal));

        await using var api = await SqlServerShop.StartAsync(GuardMode.Enforce, ProfilePath);
        var violation = await Blocked(() => api.InJob(db => Add(db, 1)));
        Assert.Equal("rows", violation.Access.Kind);

        // One INSERT needs no transaction: EF Core sends SET IMPLICIT_TRANSACTIONS OFF and commits at once.
        // So the row stays. The guard only stops the code that called SaveChanges.
        Assert.Equal(2, await Count("1 = 1"));
    });

    [RealDatabaseFact(RealDatabaseTests.SqlServerVariable)]
    public Task ExecuteUpdate_records_the_changed_rows_and_a_higher_number_is_blocked() => WithTable(async () =>
    {
        await Seed(20);
        await using (var learning = await SqlServerShop.StartAsync(GuardMode.Learn, ProfilePath))
        {
            Assert.Equal(3, await learning.InJob(db => Rename(db, upToPrice: 3)));
        }

        // Three changed rows give the step 10.
        var limit = Assert.Single(Entries(), entry => entry.StartsWith("affected:", StringComparison.Ordinal));
        Assert.StartsWith("affected: up to 10 from ", limit, StringComparison.Ordinal);
        Assert.Contains($"FROM [{Table}] AS ", limit, StringComparison.Ordinal);

        await using var api = await SqlServerShop.StartAsync(GuardMode.Enforce, ProfilePath);
        Assert.Equal(10, await api.InJob(db => Rename(db, upToPrice: 10)));
        var violation = await Blocked(() => api.InJob(db => Rename(db, upToPrice: 11)));

        Assert.Equal((ResourceAccess.AffectedKind, 100L), (violation.Access.Kind, violation.Access.UpTo));
        Assert.Single(api.Violations.Items);
    });

    [RealDatabaseTheory(RealDatabaseTests.SqlServerVariable)]
    [InlineData(true)]
    [InlineData(false)]
    public Task A_blocked_ExecuteDelete_is_undone_only_in_a_transaction_of_the_app(bool inTransaction) => WithTable(async () =>
    {
        await Seed(20);
        await using (var learning = await SqlServerShop.StartAsync(GuardMode.Learn, ProfilePath))
        {
            Assert.Equal(1, await learning.InJob(db => Delete(db, upToPrice: 1)));
        }

        await using var api = await SqlServerShop.StartAsync(GuardMode.Enforce, ProfilePath);
        var violation = await Blocked(() => api.InJob(async db =>
        {
            await using var transaction = inTransaction ? await db.Database.BeginTransactionAsync() : null;
            var deleted = await Delete(db, upToPrice: 5);
            await (transaction?.CommitAsync() ?? Task.CompletedTask);
            return deleted;
        }));

        // ExecuteDelete runs without a transaction of its own. Without the one of the app, the four rows with a
        // price from 2 to 5 were committed before the number was known.
        Assert.Equal(ResourceAccess.AffectedKind, violation.Access.Kind);
        Assert.Equal(inTransaction ? 19 : 15, await Count("1 = 1"));
    });

    [RealDatabaseFact(RealDatabaseTests.SqlServerVariable)]
    public Task After_SaveChanges_in_a_transaction_ExecuteDelete_still_gives_its_number_and_is_checked() => WithTable(async () =>
    {
        // SaveChanges runs SET NOCOUNT ON on the connection, and a transaction keeps the connection for both
        // commands. SQL Server restores the setting when a command with parameters ends, and EF Core 11 also
        // starts ExecuteDelete with SET NOCOUNT OFF. So ExecuteDelete must still give its number.
        await Seed(20);
        await using (var learning = await SqlServerShop.StartAsync(GuardMode.Learn, ProfilePath))
        {
            Assert.Equal(1, await learning.InJob(db => AddThenDelete(db, upToPrice: 1)));
        }

        Assert.Single(Entries(), entry => entry.StartsWith("affected:", StringComparison.Ordinal));

        await using var api = await SqlServerShop.StartAsync(GuardMode.Enforce, ProfilePath);
        var violation = await Blocked(() => api.InJob(db => AddThenDelete(db, upToPrice: 5)));

        // The four rows with a price from 2 to 5 are too many. The transaction is rolled back, also the new row.
        Assert.Equal(ResourceAccess.AffectedKind, violation.Access.Kind);
        Assert.Equal(20, await Count("1 = 1"));
    });

    private static Task<int> Add(SqlServerShopDb db, int count)
    {
        db.Products.AddRange(Enumerable.Range(1, count).Select(i => new SqlServerProduct { Name = $"New {i}", Price = 100 }));
        return db.SaveChangesAsync();
    }

    private static async Task<int> UpdateAndAdd(SqlServerShopDb db, int price, string name)
    {
        var product = await db.Products.SingleAsync(p => p.Name == "Cable 1");
        product.Price = price;
        db.Products.Add(new SqlServerProduct { Name = name, Price = 100 });
        return await db.SaveChangesAsync();
    }

    private static Task<int> Rename(SqlServerShopDb db, int upToPrice) =>
        db.Products.Where(p => p.Price <= upToPrice).ExecuteUpdateAsync(s => s.SetProperty(p => p.Name, p => p.Name + "!"));

    private static Task<int> Delete(SqlServerShopDb db, int upToPrice) =>
        db.Products.Where(p => p.Price <= upToPrice).ExecuteDeleteAsync();

    private static async Task<int> AddThenDelete(SqlServerShopDb db, int upToPrice)
    {
        await using var transaction = await db.Database.BeginTransactionAsync();
        await Add(db, 1);
        var deleted = await Delete(db, upToPrice);
        await transaction.CommitAsync();
        return deleted;
    }

    /// <summary>Returns the violation of a blocked call. EF Core puts it in a DbUpdateException for SaveChanges.</summary>
    private static async Task<GuardViolation> Blocked(Func<Task> work)
    {
        var exception = await Assert.ThrowsAnyAsync<Exception>(work);
        return Assert.IsType<GuardViolationException>(exception as GuardViolationException ?? exception.InnerException).Violation;
    }

    /// <summary>Creates the table, runs the test, and drops the table, also when the test fails.</summary>
    private static async Task WithTable(Func<Task> test)
    {
        await using (var connection = new SqlConnection(ConnectionString))
        {
            await connection.ExecuteAsync($"DROP TABLE IF EXISTS {Table}");
            await connection.ExecuteAsync(
                $"CREATE TABLE {Table} (Id INT IDENTITY PRIMARY KEY, Name NVARCHAR(100) NOT NULL, Price INT NOT NULL)");
        }

        try
        {
            await test();
        }
        finally
        {
            await using var connection = new SqlConnection(ConnectionString);
            await connection.ExecuteAsync($"DROP TABLE {Table}");
        }
    }

    /// <summary>Adds the products <c>Cable 1</c> to <c>Cable n</c>, with the price 1 to n. The guard does not see it.</summary>
    private static async Task Seed(int count)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.ExecuteAsync(
            $"INSERT INTO {Table} (Name, Price) VALUES {string.Join(", ", Enumerable.Range(1, count).Select(i => $"('Cable {i}', {i})"))}");
    }

    private static async Task<int> Count(string condition) =>
        await Scalar($"SELECT COUNT(*) FROM {Table} WHERE {condition}");

    private static async Task<int> Scalar(string sql)
    {
        await using var connection = new SqlConnection(ConnectionString);
        return await connection.ExecuteScalarAsync<int>(sql);
    }

    /// <summary>Sets the row limit of the one recorded command that the filter finds to 0.</summary>
    private void SetRowLimitToZero(Func<string, bool> filter)
    {
        var profile = ReadProfile();
        var entry = Assert.Single(profile[SqlServerShop.Job], entry => entry.StartsWith("rows: ", StringComparison.Ordinal) && filter(entry));
        var zero = Regex.Replace(entry, @"^rows: up to \d+ ", "rows: up to 0 ");
        profile[SqlServerShop.Job] = [.. profile[SqlServerShop.Job].Select(known => known == entry ? zero : known)];
        File.WriteAllText(ProfilePath, JsonSerializer.Serialize(profile));
    }

    private string[] Entries() => ReadProfile()[SqlServerShop.Job];

    private Dictionary<string, string[]> ReadProfile() =>
        JsonSerializer.Deserialize<Dictionary<string, string[]>>(File.ReadAllText(ProfilePath))!;

    /// <summary>
    /// An app with the guard and <see cref="SqlServerShopDb"/>, and no endpoints. The work of a test runs in a
    /// guard scope, like a background job. Disposing it stops the app, and in Learn mode that saves the profile.
    /// </summary>
    private sealed class SqlServerShop : IAsyncDisposable
    {
        public const string Job = "job shop";

        private readonly WebApplication _app;

        private SqlServerShop(GuardMode mode, string profilePath)
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            builder.Services.AddBehaviorLock(options =>
            {
                options.Mode = mode;
                options.ProfilePath = profilePath;
            });
            builder.Services.AddSingleton<IViolationSink>(Violations);
            builder.Services.AddDbContext<SqlServerShopDb>((services, options) =>
                options.UseSqlServer(ConnectionString).UseBehaviorLock(services));

            _app = builder.Build();
        }

        public CollectingSink Violations { get; } = new();

        public static async Task<SqlServerShop> StartAsync(GuardMode mode, string profilePath)
        {
            var shop = new SqlServerShop(mode, profilePath);
            await shop._app.StartAsync();
            return shop;
        }

        /// <summary>Runs the work in a guard scope. A blocked access throws in the work.</summary>
        public async Task<T> InJob<T>(Func<SqlServerShopDb, Task<T>> work)
        {
            using var job = _app.Services.GetRequiredService<GuardScopes>().Begin(Job);
            using var scope = _app.Services.CreateScope();
            return await work(scope.ServiceProvider.GetRequiredService<SqlServerShopDb>());
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
