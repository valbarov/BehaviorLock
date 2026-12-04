using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SampleApi;

namespace BehaviorLock.Tests;

/// <summary>
/// The guard records how many rows each command of EF Core changes, and it stops a command that changes more.
/// The number is known only after the command ran. So a blocked write is undone only inside a transaction.
/// <para>
/// The shop gets 20 more products, <c>Cable 1</c> to <c>Cable 20</c>, with the price 1 to 20. A command for
/// the products with a price up to n then changes n rows.
/// </para>
/// </summary>
public sealed class AffectedRowsTests : IDisposable
{
    private const string Job = "job prices";

    private readonly string _directory = Directory.CreateTempSubdirectory("behaviorlock-").FullName;

    private string ProfilePath => Path.Combine(_directory, "behavior.lock.json");

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public async Task Learn_mode_records_the_highest_number_of_changed_rows_of_each_command()
    {
        await Record(async db =>
        {
            await Rename(db, upToPrice: 1);
            await Rename(db, upToPrice: 3);
            await Rename(db, upToPrice: 2);
            await Delete(db, upToPrice: 1);
        });

        // Three changed rows give the step 10. One command shape has one entry.
        Assert.Equal(
            [
                "affected: up to 1 from DELETE FROM \"Products\" AS \"p\" WHERE \"p\".\"Price\" <= ?",
                "affected: up to 10 from UPDATE \"Products\" AS \"p\" SET \"Name\" = \"p\".\"Name\" || ? WHERE \"p\".\"Price\" <= ?",
            ],
            AffectedEntries());
    }

    [Fact]
    public async Task Enforce_mode_lets_every_number_up_to_the_limit_pass_and_blocks_a_higher_one()
    {
        await Record(db => Rename(db, upToPrice: 3));
        var limit = Assert.Single(AffectedEntries());

        await using var api = await CreateShop(GuardMode.Enforce);
        Assert.Equal(10, await InJob(api, db => Rename(db, upToPrice: 10)));
        var exception = await Assert.ThrowsAsync<GuardViolationException>(() => InJob(api, db => Rename(db, upToPrice: 11)));

        // The reported entry is the one that a person can copy to the approved file.
        Assert.Equal(limit.Replace("up to 10 ", "up to 100 "), exception.Violation.Access.ToString());
        Assert.Equal(ResourceAccess.AffectedKind, exception.Violation.Access.Kind);
        Assert.Equal([new GuardViolation(Job, exception.Violation.Access, Blocked: true)], api.Violations.Items);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_blocked_ExecuteDelete_is_undone_only_in_a_transaction_of_the_app(bool inTransaction)
    {
        await Record(db => Delete(db, upToPrice: 1));

        await using var api = await CreateShop(GuardMode.Enforce);
        await Assert.ThrowsAsync<GuardViolationException>(() => InJob(api, async db =>
        {
            await using var transaction = inTransaction ? await db.Database.BeginTransactionAsync() : null;
            var deleted = await Delete(db, upToPrice: 5);
            await (transaction?.CommitAsync() ?? Task.CompletedTask);
            return deleted;
        }));

        // ExecuteDelete runs without a transaction of its own. The guard can only stop the request then:
        // the five rows were committed before the number was known.
        var products = await api.QueryDb(db => db.Products.CountAsync());
        Assert.Equal(inTransaction ? 22 : 17, products);
    }

    [Fact]
    public async Task A_blocked_SaveChanges_with_several_commands_changes_nothing()
    {
        await RecordWithLimitZero();

        await using var api = await CreateShop(GuardMode.Enforce);
        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => InJob(api, db =>
        {
            db.Products.AddRange(new Product { Name = "Desk", Price = 50 }, new Product { Name = "Chair", Price = 40 });
            return db.SaveChangesAsync();
        }));

        // EF Core sends one command per row with SQLite, so two rows need a transaction. The guard throws
        // after the first command, and EF Core rolls the transaction back.
        Assert.IsType<GuardViolationException>(exception.InnerException);
        Assert.Equal(0, await api.QueryDb(db => db.Products.CountAsync(p => p.Name == "Desk" || p.Name == "Chair")));
    }

    [Fact]
    public async Task A_blocked_SaveChanges_with_one_command_is_committed_already()
    {
        await RecordWithLimitZero();

        await using var api = await CreateShop(GuardMode.Enforce);
        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => InJob(api, db =>
        {
            db.Products.Add(new Product { Name = "Desk", Price = 50 });
            return db.SaveChangesAsync();
        }));

        // EF Core uses no transaction when it needs only one command. So the row is in the table, but the
        // request is stopped and the violation is reported.
        Assert.IsType<GuardViolationException>(exception.InnerException);
        Assert.Equal(1, await api.QueryDb(db => db.Products.CountAsync(p => p.Name == "Desk")));
        Assert.Single(api.Violations.Items);
    }

    [Fact]
    public async Task A_profile_without_the_entry_does_not_check_the_number()
    {
        // A profile from an older version has the statement, but no number of changed rows.
        await Record(db => Rename(db, upToPrice: 1));
        RemoveEntries("affected:");

        await using var api = await CreateShop(GuardMode.Enforce);
        Assert.Equal(20, await InJob(api, db => Rename(db, upToPrice: 20)));

        Assert.Empty(api.Violations.Items);
    }

    [Fact]
    public async Task The_option_check_limits_turns_the_record_and_the_check_off()
    {
        await Record(db => Rename(db, upToPrice: 1), options => options.CheckLimits = false);
        Assert.Empty(AffectedEntries());

        await Record(db => Rename(db, upToPrice: 1));
        await using var api = await CreateShop(GuardMode.Enforce, options => options.CheckLimits = false);
        Assert.Equal(20, await InJob(api, db => Rename(db, upToPrice: 20)));

        Assert.Empty(api.Violations.Items);
    }

    [Fact]
    public async Task A_higher_number_is_only_reported_when_limits_are_not_enforced()
    {
        await Record(db => Rename(db, upToPrice: 1));

        await using var api = await CreateShop(GuardMode.Enforce, options => options.EnforceLimits = false);
        Assert.Equal(20, await InJob(api, db => Rename(db, upToPrice: 20)));

        var violation = Assert.Single(api.Violations.Items);
        Assert.Equal((ResourceAccess.AffectedKind, 100L, false), (violation.Access.Kind, violation.Access.UpTo, violation.Blocked));
    }

    [Fact]
    public async Task A_query_gives_no_number_of_changed_rows()
    {
        await Record(async db =>
        {
            await db.Products.Where(p => p.Price <= 3).ToListAsync();
            return 0;
        });

        Assert.Empty(AffectedEntries());
    }

    // Changes the name of each product with a price up to the given one. Returns the number of changed rows.
    private static Task<int> Rename(ShopDb db, int upToPrice) =>
        db.Products.Where(p => p.Price <= upToPrice).ExecuteUpdateAsync(s => s.SetProperty(p => p.Name, p => p.Name + "!"));

    private static Task<int> Delete(ShopDb db, int upToPrice) =>
        db.Products.Where(p => p.Price <= upToPrice).ExecuteDeleteAsync();

    /// <summary>
    /// Records a profile in which an INSERT of SaveChanges may change no row. With SQLite, EF Core sends one
    /// command per row, so a recording gives at least <c>up to 1</c>. A lower limit stands for any command that
    /// changes more rows than the profile allows.
    /// </summary>
    private async Task RecordWithLimitZero()
    {
        await Record(db =>
        {
            db.Products.Add(new Product { Name = "Lamp", Price = 30 });
            return db.SaveChangesAsync();
        });

        var insert = Assert.Single(AffectedEntries());
        Assert.StartsWith("affected: up to 1 from INSERT INTO \"Products\"", insert);
        ReplaceEntry(insert, insert.Replace("up to 1 ", "up to 0 "));
    }

    private async Task Record(Func<ShopDb, Task<int>> work, Action<BehaviorLockOptions>? configure = null)
    {
        File.Delete(ProfilePath);
        await using var api = await CreateShop(GuardMode.Learn, configure);
        await InJob(api, work);

        // Disposing the API stops the host, and that saves the profile.
    }

    private async Task Record(Func<ShopDb, Task> work) =>
        await Record(async db =>
        {
            await work(db);
            return 0;
        });

    /// <summary>Starts the sample API with 20 more products. The guard does not see them being added.</summary>
    private async Task<GuardedApi> CreateShop(GuardMode mode, Action<BehaviorLockOptions>? configure = null)
    {
        var api = new GuardedApi(mode, ProfilePath) { Configure = configure };
        await api.QueryDb(db =>
        {
            db.Products.AddRange(Enumerable.Range(1, 20).Select(i => new Product { Name = $"Cable {i}", Price = i }));
            return db.SaveChangesAsync();
        });

        return api;
    }

    // Runs the work in a guard scope, like a background job. A blocked access throws in the work.
    private static async Task<T> InJob<T>(GuardedApi api, Func<ShopDb, Task<T>> work)
    {
        using var job = api.Services.GetRequiredService<GuardScopes>().Begin(Job);
        using var scope = api.Services.CreateScope();
        return await work(scope.ServiceProvider.GetRequiredService<ShopDb>());
    }

    private string[] AffectedEntries() =>
        ReadProfile().TryGetValue(Job, out var entries) ? [.. entries.Where(entry => entry.StartsWith("affected:"))] : [];

    private void RemoveEntries(string prefix)
    {
        var profile = ReadProfile();
        profile[Job] = [.. profile[Job].Where(entry => !entry.StartsWith(prefix))];
        File.WriteAllText(ProfilePath, JsonSerializer.Serialize(profile));
    }

    private void ReplaceEntry(string entry, string replacement)
    {
        var profile = ReadProfile();
        profile[Job] = [.. profile[Job].Select(known => known == entry ? replacement : known)];
        File.WriteAllText(ProfilePath, JsonSerializer.Serialize(profile));
    }

    private Dictionary<string, string[]> ReadProfile() =>
        JsonSerializer.Deserialize<Dictionary<string, string[]>>(File.ReadAllText(ProfilePath))!;
}
