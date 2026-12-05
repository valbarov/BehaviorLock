using System.Data.Common;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static BehaviorLock.Tests.EfCoreSqlServerCommands;

namespace BehaviorLock.Tests;

/// <summary>
/// EF Core for SQL Server inserts two or more new rows of a table with one <c>MERGE</c>, and each row of its
/// <c>VALUES</c> list ends with the position of the row: <c>(@p0, @p1, 0), (@p2, @p3, 1)</c>. The normalizer
/// joins such rows into one row, <c>(?, ?, 0)</c>, so a save with another number of new rows has the same
/// shape. Lists with other literals keep their length, because an attacker who writes a literal could add a row.
/// </summary>
public sealed class EfCoreMergeRowsTests : IDisposable
{
    private const string Endpoint = "POST /orders";

    private const string ProductsMerge =
        "MERGE [Products] USING ( VALUES (?, ?, 0)) AS i ([Name], [Price], _Position) ON ?=? WHEN NOT MATCHED THEN " +
        "INSERT ([Name], [Price]) VALUES (i.[Name], i.[Price]) OUTPUT INSERTED.[Id], i._Position";

    private readonly SqlNormalizer _normalizer = new();

    private readonly string _directory = Directory.CreateTempSubdirectory("behaviorlock-").FullName;

    private string ProfilePath => Path.Combine(_directory, "behavior.lock.json");

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void The_merge_of_EF_Core_has_one_shape_for_any_number_of_new_rows()
    {
        string[] expected = ["SET IMPLICIT_TRANSACTIONS OFF", "SET NOCOUNT ON", ProductsMerge];

        Assert.Equal(expected, Shape(Insert2));
        Assert.Equal(expected, Shape(Insert3));
        Assert.Equal(expected, Shape(Insert5));

        // A save of 50 rows sends two commands, with 42 and 8 rows, in a transaction: no SET IMPLICIT_TRANSACTIONS OFF.
        Assert.All(Insert50, command => Assert.Equal(expected, Shape(command)));
    }

    [Fact]
    public void The_limits_of_the_merge_have_one_key_for_any_number_of_new_rows()
    {
        var two = Shapes(Insert2);

        foreach (var command in (string[])[Insert3, Insert5, .. Insert50])
        {
            var shapes = Shapes(command);
            Assert.Equal(two.Statements, shapes.Statements);
            Assert.Equal(two.Rows, shapes.Rows);
            Assert.Equal(two.Affected, shapes.Affected);
        }

        Assert.Contains("VALUES (?, ?, 0)", two.Rows.Key, StringComparison.Ordinal);
    }

    [Fact]
    public void One_new_row_is_an_insert_with_its_own_shape()
    {
        // Record a save of one row and a save of several rows: the two have different shapes.
        Assert.Equal(
            ["SET IMPLICIT_TRANSACTIONS OFF", "SET NOCOUNT ON", "INSERT INTO [Products] ([Name], [Price]) OUTPUT INSERTED.[Id] VALUES (?)"],
            Shape(Insert1));
    }

    [Fact]
    public void Each_merge_of_a_save_joins_its_own_rows()
    {
        Assert.Equal(
            [
                "SET NOCOUNT ON",
                ProductsMerge,
                "MERGE [Tags] USING ( VALUES (?, 0)) AS i ([Label], _Position) ON ?=? WHEN NOT MATCHED THEN INSERT ([Label]) VALUES (i.[Label]) OUTPUT INSERTED.[Id], i._Position",
            ],
            Shape(TwoTables));

        // Rows without a value for a column with a default value get a MERGE of their own, again from position 0.
        Assert.Equal(
            [
                "SET NOCOUNT ON",
                "MERGE [Items] USING ( VALUES (?, 0)) AS i ([Name], _Position) ON ?=? WHEN NOT MATCHED THEN INSERT ([Name]) VALUES (i.[Name]) OUTPUT INSERTED.[Id], INSERTED.[Stock], i._Position",
                "MERGE [Items] USING ( VALUES (?, ?, 0)) AS i ([Name], [Stock], _Position) ON ?=? WHEN NOT MATCHED THEN INSERT ([Name], [Stock]) VALUES (i.[Name], i.[Stock]) OUTPUT INSERTED.[Id], i._Position",
            ],
            Shape(TwoColumnSets));

        Assert.Equal(
            [
                "SET NOCOUNT ON",
                "DELETE FROM [Products] OUTPUT ? WHERE [Id] = ?",
                "UPDATE [Products] SET [Price] = ? OUTPUT ? WHERE [Id] = ?",
                ProductsMerge,
            ],
            Shape(InsertsUpdateDelete));

        // From four new rows of a table with a trigger, the MERGE writes the new keys INTO a table variable.
        Assert.Equal(
            [
                "SET NOCOUNT ON",
                "DECLARE ? TABLE ([Id] int, [_Position] [int])",
                "MERGE [Logged] USING ( VALUES (?, 0)) AS i ([Name], _Position) ON ?=? WHEN NOT MATCHED THEN INSERT ([Name]) VALUES (i.[Name]) OUTPUT INSERTED.[Id], i._Position INTO ?",
                "SELECT [i].[Id] FROM ? i ORDER BY [i].[_Position]",
            ],
            Shape(Trigger5));
        Assert.Equal(["p0", "p1", "p2", "p3", "p4"], Shapes(Trigger5).ParameterNames);
    }

    [Fact]
    public void The_other_inserts_of_EF_Core_keep_their_shapes()
    {
        Assert.Equal(
            ["SET IMPLICIT_TRANSACTIONS OFF", "SET NOCOUNT ON", "INSERT INTO [Codes] ([Key], [Name]) VALUES (?)"],
            Shape(KeyWithoutGeneration));

        Assert.Equal(
            [
                "SET NOCOUNT ON",
                "INSERT INTO [Items] ([Name]) OUTPUT INSERTED.[Id], INSERTED.[Stock] VALUES (?)",
                "INSERT INTO [Items] ([Name], [Stock]) OUTPUT INSERTED.[Id] VALUES (?)",
                "INSERT INTO [Items] ([Name]) OUTPUT INSERTED.[Id], INSERTED.[Stock] VALUES (?)",
                "INSERT INTO [Items] ([Name], [Stock]) OUTPUT INSERTED.[Id] VALUES (?)",
            ],
            Shape(OneInsertPerRow));

        Assert.Equal(
            ["SET NOCOUNT ON", .. Enumerable.Repeat<string[]>(["INSERT INTO [Logged] ([Name]) VALUES (?)", "SELECT [Id] FROM [Logged] WHERE @@ROWCOUNT = ? AND [Id] = scope_identity()"], 3).SelectMany(pair => pair)],
            Shape(Trigger3));
    }

    [Theory]
    [InlineData("VALUES (@a, @b, 0)", "VALUES (?, ?, ?)")] // one row
    [InlineData("VALUES (@a, 1), (@b, 2)", "VALUES (?, ?), (?, ?)")] // not from 0
    [InlineData("VALUES (@a, 0), (@b, 2)", "VALUES (?, ?), (?, ?)")] // a gap
    [InlineData("VALUES (@a, 1), (@b, 0)", "VALUES (?, ?), (?, ?)")] // another order
    [InlineData("VALUES (@a, 0), (@b, 0)", "VALUES (?, ?), (?, ?)")] // the same position twice
    [InlineData("VALUES (@a, 0), (@b, 01)", "VALUES (?, ?), (?, ?)")] // not written as EF Core writes it
    [InlineData("VALUES (@a, 0), (@b, 1.0)", "VALUES (?, ?), (?, ?)")] // not a whole number
    [InlineData("VALUES (@a, 0), (@b, 0x1)", "VALUES (?, ?), (?, ?)")]
    [InlineData("VALUES (@a, 0), (@b, -1)", "VALUES (?, ?), (?, -?)")]
    [InlineData("VALUES (@a, 0), (@b, $1)", "VALUES (?, ?), (?, ?)")] // money
    [InlineData("VALUES (@a, 'x', 0), (@b, 'y', 1)", "VALUES (?, ?, ?), (?, ?, ?)")] // a literal in another place
    [InlineData("VALUES (0, @a), (1, @b)", "VALUES (?, ?), (?, ?)")] // the position first
    [InlineData("VALUES ('a', 0), ('b', 1)", "VALUES (?, ?), (?, ?)")] // literals only
    [InlineData("VALUES (0), (1), (2)", "VALUES (?), (?), (?)")] // positions only
    [InlineData("VALUES (@a, 0), (@b, 1), ('c', 2)", "VALUES (?, ?), (?, ?), (?, ?)")] // a row of literals after them
    [InlineData("VALUES ('c', 0), (@a, 0), (@b, 1)", "VALUES (?, ?), (?, ?), (?, ?)")] // a row of literals before them
    [InlineData("VALUES (@a, 0), (@b, 1), (@c)", "VALUES (?, ?), (?, ?), (?)")] // a row without a position
    [InlineData("VALUES (@a, @b, 0), (@c, 1)", "VALUES (?, ?, ?), (?, ?)")] // rows of another length
    [InlineData("VALUES (@a, 0), /* x */ (@b, 1)", "VALUES (?, ?), /* x */ (?, ?)")]
    [InlineData("VALUES (@a, 0), (@@IDENTITY, 1)", "VALUES (?, ?), (@@IDENTITY, ?)")] // a variable of the server
    [InlineData("VALUES (@a, 0), (@a, 1)", "VALUES (?, ?), (?, ?)")] // a parameter twice
    [InlineData("VALUES (@a, 0), (@A, 1)", "VALUES (?, ?), (?, ?)")] // the same parameter in other letters
    [InlineData("VALUES (@a, 0), (@b.c, 1)", "VALUES (?, ?), (?.c, ?)")]
    [InlineData("VALUES (@a, 0), (@ｂ, 1)", "VALUES (?, ?), (?, ?)")] // a name that is not ASCII
    public void Other_lists_with_a_literal_keep_their_length(string values, string expected)
    {
        Assert.Equal([$"INSERT INTO T (A, P) {expected}"], _normalizer.Normalize($"INSERT INTO T (A, P) {values}", SqlDialect.SqlServer));
    }

    [Fact]
    public void Rows_that_are_not_right_after_VALUES_keep_their_length()
    {
        Assert.Equal(
            ["SELECT * FROM T WHERE (A, P) IN ((?, ?), (?, ?))"],
            _normalizer.Normalize("SELECT * FROM T WHERE (A, P) IN ((@a, 0), (@b, 1))", SqlDialect.SqlServer));
    }

    [Fact]
    public void The_joined_row_is_no_shape_of_any_other_text()
    {
        // A literal is always "?" in a shape. So "0" at the end of a row comes only from joined rows.
        var joined = Assert.Single(_normalizer.Normalize("INSERT INTO T (A, P) VALUES (@a, 0), (@b, 1)", SqlDialect.SqlServer));

        Assert.Equal("INSERT INTO T (A, P) VALUES (?, 0)", joined);
        Assert.NotEqual(joined, Assert.Single(_normalizer.Normalize("INSERT INTO T (A, P) VALUES (@a, 0)", SqlDialect.SqlServer)));
        Assert.NotEqual(joined, Assert.Single(_normalizer.Normalize("INSERT INTO T (A, P) VALUES ('a', 0)", SqlDialect.SqlServer)));
        Assert.NotEqual(joined, Assert.Single(_normalizer.Normalize("INSERT INTO T (A, P) VALUES (@a, [0])", SqlDialect.SqlServer)));
        Assert.NotEqual(joined, Assert.Single(_normalizer.Normalize("INSERT INTO T (A, P) VALUES (@a, /*0*/)", SqlDialect.SqlServer)));
    }

    [Fact]
    public void The_internal_number_mark_in_the_input_is_no_number()
    {
        var shape = Assert.Single(_normalizer.Normalize("INSERT INTO T (A, P) VALUES (@a, \u00020), (@b, \u00021)", SqlDialect.SqlServer));

        Assert.DoesNotContain(", 0)", shape, StringComparison.Ordinal);
        Assert.Contains('�', shape);
    }

    [Theory]
    [InlineData(SqlDialect.SqlServer)]
    [InlineData(SqlDialect.PostgreSql)]
    [InlineData(SqlDialect.MySql)]
    [InlineData(SqlDialect.Standard)]
    [InlineData(SqlDialect.Unknown)]
    public void The_rows_are_joined_in_every_dialect(SqlDialect dialect)
    {
        Assert.Equal(
            ["INSERT INTO T (A, B, P) VALUES (?, ?, 0)"],
            _normalizer.Normalize("INSERT INTO T (A, B, P) VALUES (@p0, @p1, 0), (@p2, @p3, 1)", dialect));
    }

    [Fact]
    public void Rows_with_colon_parameters_are_joined_where_the_drivers_use_them()
    {
        Assert.Equal(
            ["INSERT INTO T (A, P) VALUES (?, 0)"],
            _normalizer.Normalize("INSERT INTO T (A, P) VALUES (:p0, 0), (:p1, 1)", SqlDialect.Standard));
    }

    [Fact]
    public void An_injection_into_a_position_cannot_repeat_a_parameter_of_the_command()
    {
        // The app writes the position of the last row into the text, and the attacker adds a row with the values
        // of the first row. The parameter @a0 is then in the command twice, so the rows are not joined.
        const string Insert = "INSERT INTO Lines (Sku, Pos) VALUES (@a0, 0), (@a1, {0})";
        var recorded = Shape(string.Format(Insert, "1"));
        var attack = Shape(string.Format(Insert, "1), (@a0, 2"));

        Assert.Equal(["INSERT INTO Lines (Sku, Pos) VALUES (?, 0)"], recorded);
        Assert.Equal(["INSERT INTO Lines (Sku, Pos) VALUES (?, ?), (?, ?), (?, ?)"], attack);

        // The same with a parameter of another statement of the command, and with ":" or other letters.
        Assert.Equal(
            ["UPDATE Orders SET Total = ? WHERE Id = ?", "INSERT INTO Lines (Sku, Pos) VALUES (?, ?), (?, ?), (?, ?)"],
            Shape("UPDATE Orders SET Total = @total WHERE Id = @id; INSERT INTO Lines (Sku, Pos) VALUES (@a0, 0), (@a1, 1), (@total, 2)"));
        Assert.Equal(
            ["INSERT INTO Lines (Sku, Pos) VALUES (?, ?), (?, ?), (?, ?)"],
            Shape("INSERT INTO Lines (Sku, Pos) VALUES (@a0, 0), (@a1, 1), (@A0, 2)"));
        Assert.Equal(
            ["INSERT INTO Lines (Sku, Pos) VALUES (?, ?), (?, ?), (?, ?)"],
            _normalizer.Normalize("INSERT INTO Lines (Sku, Pos) VALUES (:a0, 0), (:a1, 1), (@a0, 2)", SqlDialect.Standard));
    }

    [Fact]
    public void An_injection_into_a_position_with_a_new_parameter_name_is_blocked()
    {
        // A new name gives the joined shape, but the command has no parameter of that name. The guard then does
        // not normalize the command. In MySQL @evil would be a variable of the session.
        const string Insert = "INSERT INTO Lines (Sku, Pos) VALUES (@a0, 0), (@a1, {0})";
        var profile = new EndpointProfile();
        Guard(GuardMode.Learn, profile).Check(string.Format(Insert, "1"), SqlDialect.SqlServer, Parameters(2));

        var sink = new CollectingSink();
        var enforce = Guard(GuardMode.Enforce, profile, sink);
        var attack = string.Format(Insert, "1), (@evil, 2");
        var exception = Assert.Throws<GuardViolationException>(() => enforce.Check(attack, SqlDialect.SqlServer, Parameters(2)));

        Assert.Equal(ResourceAccess.Sql(attack), exception.Violation.Access);

        // A legal command with three rows and its three parameters passes.
        enforce.Check("INSERT INTO Lines (Sku, Pos) VALUES (@a0, 0), (@a1, 1), (@a2, 2)", SqlDialect.SqlServer, Parameters(3));
        Assert.Single(sink.Items);
    }

    [Fact]
    public void The_names_of_the_joined_rows_must_be_parameters_of_the_command()
    {
        var shapes = Shapes(Insert3);
        Assert.Equal(["p0", "p1", "p2", "p3", "p4", "p5"], shapes.ParameterNames);
        Assert.Same(shapes, shapes.For(Insert3, Parameters(6, "p")));
        Assert.Equal([ResourceAccess.Sql(Insert3.Trim())], shapes.For(Insert3, Parameters(5, "p")).Statements);

        // A save of many rows has many names, and the check uses a set for them.
        var many = Shapes(Insert50[0]);
        Assert.Equal(84, many.ParameterNames.Length);
        Assert.Same(many, many.For(Insert50[0], Parameters(84, "p")));
        Assert.Single(many.For(Insert50[0], Parameters(83, "p")).Statements);
    }

    [Fact]
    public void The_fixtures_are_the_text_that_EF_Core_sends()
    {
        Assert.Equal([Insert1], Saved(db => db.Products.AddRange(Products(1))));
        Assert.Equal([Insert2], Saved(db => db.Products.AddRange(Products(2))));
        Assert.Equal([Insert3], Saved(db => db.Products.AddRange(Products(3))));
        Assert.Equal([Insert5], Saved(db => db.Products.AddRange(Products(5))));
        Assert.Equal(Insert50, Saved(db => db.Products.AddRange(Products(50))));
        Assert.Equal([TwoTables], Saved(db =>
        {
            db.Products.AddRange(Products(2));
            db.Tags.AddRange(new FakeTag { Label = "a" }, new FakeTag { Label = "b" });
        }));
        Assert.Equal([InsertsUpdateDelete], Saved(db =>
        {
            var (changed, removed) = (new FakeProduct { Id = 100 }, new FakeProduct { Id = 101 });
            db.Products.AttachRange(changed, removed);
            db.Products.AddRange(Products(3));
            changed.Price = 9;
            db.Products.Remove(removed);
        }));
        Assert.Equal([UpdateAndInsert], Saved(db =>
        {
            var changed = new FakeProduct { Id = 100 };
            db.Products.Attach(changed);
            changed.Price = 9;
            db.Products.Add(new FakeProduct { Name = "new", Price = 2 });
        }));
        Assert.Equal([TwoColumnSets], Saved(db => db.Items.AddRange(Items(0, 0, 7, 7))));
        Assert.Equal([OneInsertPerRow], Saved(db => db.Items.AddRange(Items(0, 7, 0, 7))));
        Assert.Equal([KeyWithoutGeneration], Saved(db => db.Codes.AddRange(Enumerable.Range(1, 3).Select(i => new FakeCode { Key = $"k{i}", Name = "a" }))));
        Assert.Equal([Trigger2], Saved(db => db.Logged.AddRange(Logged(2))));
        Assert.Equal([Trigger3], Saved(db => db.Logged.AddRange(Logged(3))));
        Assert.Equal([Trigger5], Saved(db => db.Logged.AddRange(Logged(5))));
    }

    [Fact]
    public void SaveChanges_uses_no_transaction_for_one_command_with_one_statement_that_changes_rows()
    {
        // One new row, or one MERGE for several new rows of a table: no transaction, so a blocked one stays.
        Assert.DoesNotContain(FakeSqlServerConnection.TransactionStart, Log(db => db.Products.AddRange(Products(1))));
        Assert.DoesNotContain(FakeSqlServerConnection.TransactionStart, Log(db => db.Products.AddRange(Products(2))));
        Assert.DoesNotContain(FakeSqlServerConnection.TransactionStart, Log(db => db.Products.AddRange(Products(5))));

        // Several statements in one command, or several commands: a transaction.
        Assert.Equal(FakeSqlServerConnection.TransactionStart, Log(db =>
        {
            var changed = new FakeProduct { Id = 100 };
            db.Products.Attach(changed);
            changed.Price = 9;
            db.Products.Add(new FakeProduct { Name = "new", Price = 2 });
        })[0]);
        Assert.Equal(FakeSqlServerConnection.TransactionStart, Log(db => db.Logged.AddRange(Logged(1)))[0]);
        Assert.Equal(FakeSqlServerConnection.TransactionStart, Log(db => db.Products.AddRange(Products(50)))[0]);
    }

    [Fact]
    public void ExecuteUpdate_and_ExecuteDelete_have_several_statements_only_with_EF_Core_11()
    {
        var connection = new FakeSqlServerConnection();
        using (var db = FakeShopDb.Create(connection))
        {
            var upToPrice = 3;
            db.Products.Where(p => p.Price <= upToPrice).ExecuteUpdate(s => s.SetProperty(p => p.Name, p => p.Name + "!"));
            db.Products.Where(p => p.Price <= upToPrice).ExecuteDelete();
        }

        string[] expected = typeof(DbContext).Assembly.GetName().Version!.Major >= 11
            ? [ExecuteUpdate11, ExecuteDelete11]
            : [ExecuteUpdate10, ExecuteDelete10];
        Assert.Equal(expected, connection.Commands);

        // So a profile from EF Core 10 has a sql: entry, and one from EF Core 11 has sql-batch: entries.
        Assert.Single(Shape(ExecuteUpdate10));
        Assert.Equal(["SET NOCOUNT OFF", Assert.Single(Shape(ExecuteUpdate10))], Shape(ExecuteUpdate11));
        Assert.Equal(["SET NOCOUNT OFF", Assert.Single(Shape(ExecuteDelete10))], Shape(ExecuteDelete11));
    }

    [Fact]
    public async Task A_save_recorded_with_two_new_rows_passes_with_three_and_seven_in_Enforce_mode()
    {
        await using (var learning = await FakeShop.StartAsync(GuardMode.Learn, ProfilePath))
        {
            Assert.Equal(2, await learning.InJob(db => Add(db, 2)));
        }

        await using var api = await FakeShop.StartAsync(GuardMode.Enforce, ProfilePath);
        Assert.Equal(3, await api.InJob(db => Add(db, 3)));
        Assert.Equal(7, await api.InJob(db => Add(db, 7)));
        Assert.Equal(2, await api.InJob(db => Add(db, 2)));

        Assert.Empty(api.Violations.Items);

        // An injection that adds a row with the values of another row is still blocked.
        var attack = Insert2.Replace("(@p2, @p3, 1))", "(@p2, @p3, 1), (@p0, @p1, 2))", StringComparison.Ordinal);
        await Assert.ThrowsAsync<GuardViolationException>(() => api.InJob(db => db.Database.ExecuteSqlRawAsync(attack, "a", 1, "b", 2)));
    }

    [Fact]
    public async Task Saves_with_different_numbers_of_new_rows_record_one_statement_and_one_row_limit()
    {
        await using (var learning = await FakeShop.StartAsync(GuardMode.Learn, ProfilePath))
        {
            await learning.InJob(db => Add(db, 2));
            await learning.InJob(db => Add(db, 3));
            await learning.InJob(db => Add(db, 7));
        }

        var entries = JsonSerializer.Deserialize<Dictionary<string, string[]>>(File.ReadAllText(ProfilePath))![FakeShop.Job];

        Assert.Equal($"sql-batch: {ProductsMerge}", Assert.Single(entries, entry => entry.Contains("MERGE", StringComparison.Ordinal) && entry.StartsWith("sql-batch:", StringComparison.Ordinal)));
        var limit = Assert.Single(entries, entry => entry.StartsWith("rows:", StringComparison.Ordinal));
        Assert.Equal($"rows: up to 10 from SET IMPLICIT_TRANSACTIONS OFF; SET NOCOUNT ON; {ProductsMerge}", limit);

        // A reader of SQL Server with SET NOCOUNT ON gives -1 changed rows, so there is no affected: entry.
        Assert.DoesNotContain(entries, entry => entry.StartsWith("affected:", StringComparison.Ordinal));
    }

    private static Task<int> Add(FakeShopDb db, int count)
    {
        db.Products.AddRange(Products(count));
        return db.SaveChangesAsync();
    }

    private static IEnumerable<FakeProduct> Products(int count) =>
        Enumerable.Range(1, count).Select(i => new FakeProduct { Name = $"n{i}", Price = i });

    private static IEnumerable<FakeItem> Items(params int[] stocks) =>
        stocks.Select((stock, i) => new FakeItem { Name = $"n{i}", Stock = stock });

    private static IEnumerable<FakeLogged> Logged(int count) =>
        Enumerable.Range(1, count).Select(i => new FakeLogged { Name = $"n{i}" });

    /// <summary>The commands of one SaveChanges, with LF line ends and without the line end after the last one.</summary>
    private static string[] Saved(Action<FakeShopDb> change) =>
        [.. Log(change).Where(line => line != FakeSqlServerConnection.TransactionStart).Select(command => command.TrimEnd('\n'))];

    private static List<string> Log(Action<FakeShopDb> change)
    {
        var connection = new FakeSqlServerConnection();
        using var db = FakeShopDb.Create(connection);
        change(db);
        db.SaveChanges();
        return connection.Log;
    }

    private IReadOnlyList<string> Shape(string sql) => _normalizer.Normalize(sql, SqlDialect.SqlServer);

    private static CommandShapes Shapes(string sql) => CommandShapes.Create(new SqlNormalizer(), sql, SqlDialect.SqlServer);

    /// <summary>The parameters a0, a1 and so on, or with another prefix.</summary>
    private static DbParameterCollection Parameters(int count, string prefix = "a")
    {
        var command = new SqlCommand();
        for (var i = 0; i < count; i++)
        {
            command.Parameters.AddWithValue($"@{prefix}{i}", i);
        }

        return command.Parameters;
    }

    private static SqlCommandGuard Guard(GuardMode mode, EndpointProfile profile, CollectingSink? sink = null)
    {
        var accessor = new GuardContextAccessor { Current = new GuardContext(Endpoint) };
        return new SqlCommandGuard(
            new AccessGuard(accessor, profile, sink is null ? [] : [sink], new LiveSettings(mode)), new SqlNormalizer());
    }

    /// <summary>
    /// An app with the guard and <see cref="FakeShopDb"/> over a <see cref="FakeSqlServerConnection"/>, and no
    /// endpoints. The work runs in a guard scope. Disposing the app stops it, and in Learn mode that saves the profile.
    /// </summary>
    private sealed class FakeShop : IAsyncDisposable
    {
        public const string Job = "job shop";

        private readonly WebApplication _app;

        private FakeShop(GuardMode mode, string profilePath)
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
            builder.Services.AddDbContext<FakeShopDb>((services, options) =>
                options.UseSqlServer(new FakeSqlServerConnection()).UseBehaviorLock(services));

            _app = builder.Build();
        }

        public CollectingSink Violations { get; } = new();

        public static async Task<FakeShop> StartAsync(GuardMode mode, string profilePath)
        {
            var shop = new FakeShop(mode, profilePath);
            await shop._app.StartAsync();
            return shop;
        }

        public async Task<T> InJob<T>(Func<FakeShopDb, Task<T>> work)
        {
            using var job = _app.Services.GetRequiredService<GuardScopes>().Begin(Job);
            using var scope = _app.Services.CreateScope();
            return await work(scope.ServiceProvider.GetRequiredService<FakeShopDb>());
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
