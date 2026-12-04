using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BehaviorLock.Tests;

/// <summary>
/// Several instances of an app share one pending store. An instance is here a collector with a store of
/// its own for the same file, as each process has them.
/// </summary>
public sealed class SharedPendingStoreTests : IDisposable
{
    private const string Endpoint = "GET /products";

    private readonly string _directory = Directory.CreateTempSubdirectory("behaviorlock-").FullName;
    private readonly CollectingLogs _logs = new();
    private readonly ILoggerFactory _loggers;

    public SharedPendingStoreTests() => _loggers = LoggerFactory.Create(builder => builder.AddProvider(_logs));

    private string PendingPath => Path.Combine(_directory, "behavior.lock.pending.json");

    private string LockPath => PendingPath + ".lock";

    public void Dispose()
    {
        _loggers.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public void Two_instances_add_to_one_file()
    {
        var first = Instance();
        var second = Instance();

        Report(first, "SELECT * FROM A");
        first.Write();
        Report(second, "SELECT * FROM B");
        second.Write();

        Assert.Equal(["sql: SELECT * FROM A", "sql: SELECT * FROM B"], ReadFile()[Endpoint]);
        Assert.Empty(_logs.Items);
    }

    [Fact]
    public async Task Instances_that_write_at_the_same_time_lose_nothing()
    {
        const int instances = 8;
        const int rounds = 10;

        await Task.WhenAll(Enumerable.Range(0, instances).Select(instance => Task.Run(() =>
        {
            // All accesses are of one endpoint, so its limit must not stop them.
            var pending = Instance(perEndpoint: instances * rounds);
            for (var round = 0; round < rounds; round++)
            {
                Report(pending, $"SELECT * FROM T{instance}_{round}");
                pending.Write();
            }
        })));

        Assert.Equal(instances * rounds, ReadFile()[Endpoint].Length);
        Assert.Empty(_logs.Items);
    }

    [Fact]
    public void The_limit_counts_for_all_instances_together()
    {
        var first = Instance(limit: 2);
        var second = Instance(limit: 2);

        Report(first, "SELECT * FROM A");
        Report(first, "SELECT * FROM B");
        first.Write();

        // The second instance has not seen the file yet, so it collects the access. The file is full.
        Report(second, "SELECT * FROM C");
        second.Write();

        Assert.Equal(["sql: SELECT * FROM A", "sql: SELECT * FROM B"], ReadFile()[Endpoint]);

        // Now the instance knows that the file is full, and says so once.
        Report(second, "SELECT * FROM D");
        Report(second, "SELECT * FROM E");
        Assert.Single(_logs.Warnings, warning => warning.Contains("is full (2 accesses)"));
    }

    [Fact]
    public void The_highest_limit_of_all_instances_stays()
    {
        var first = Instance();
        var second = Instance();

        first.Report(new GuardViolation(Endpoint, ResourceAccess.Rows("SELECT * FROM A", 1000), Blocked: false));
        first.Write();
        second.Report(new GuardViolation(Endpoint, ResourceAccess.Rows("SELECT * FROM A", 100), Blocked: false));
        second.Write();

        Assert.Equal(["rows: up to 1000 from SELECT * FROM A"], ReadFile()[Endpoint]);
    }

    [Fact]
    public void An_entry_that_a_person_took_out_is_not_written_back()
    {
        var pending = Instance();
        Report(pending, "SELECT * FROM A");
        pending.Write();

        // A person has reviewed the entry and takes it out, while the app runs.
        File.WriteAllText(PendingPath, "{}");

        Report(pending, "SELECT * FROM B");
        pending.Write();
        Assert.Equal(["sql: SELECT * FROM B"], ReadFile()[Endpoint]);

        // When the access comes again, it is new again.
        Report(pending, "SELECT * FROM A");
        pending.Write();
        Assert.Equal(["sql: SELECT * FROM A", "sql: SELECT * FROM B"], ReadFile()[Endpoint]);
    }

    [Fact]
    public async Task A_new_instance_takes_out_what_its_profile_allows_and_keeps_the_rest()
    {
        var old = Instance();
        Report(old, "SELECT * FROM A");
        Report(old, "SELECT * FROM B");
        old.Write();

        // The next version of the app has a test for the first access. One instance of it starts.
        var profile = new EndpointProfile();
        profile.Allow(Endpoint, ResourceAccess.Sql("SELECT * FROM A"));
        var next = Instance(profile);
        await next.StartAsync(CancellationToken.None);
        await next.StopAsync(CancellationToken.None);

        Assert.Equal(["sql: SELECT * FROM B"], ReadFile()[Endpoint]);

        // The old instance still runs. Its next write does not bring the entry back.
        Report(old, "SELECT * FROM C");
        old.Write();

        Assert.Equal(["sql: SELECT * FROM B", "sql: SELECT * FROM C"], ReadFile()[Endpoint]);
    }

    [Fact]
    public void A_lock_of_another_instance_delays_the_write_and_loses_nothing()
    {
        var pending = Instance(lockTimeout: TimeSpan.FromMilliseconds(100));
        Report(pending, "SELECT * FROM A");

        using (new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            pending.Write();
            pending.Write();

            Assert.False(File.Exists(PendingPath));
        }

        // The error is logged once, not at each interval.
        Assert.Contains("cannot write the pending file", Assert.Single(_logs.Errors));

        Report(pending, "SELECT * FROM B");
        pending.Write();

        Assert.Equal(["sql: SELECT * FROM A", "sql: SELECT * FROM B"], ReadFile()[Endpoint]);
    }

    [Fact]
    public void A_write_leaves_the_pending_file_and_the_lock_file_only()
    {
        var pending = Instance();
        Report(pending, "SELECT * FROM A");
        pending.Write();
        Report(pending, "SELECT * FROM B");
        pending.Write();

        Assert.Equal([PendingPath, LockPath], Directory.GetFiles(_directory).Order());
    }

    [Fact]
    public async Task An_instance_without_a_new_access_writes_no_file()
    {
        var pending = Instance();
        await pending.StartAsync(CancellationToken.None);
        await pending.StopAsync(CancellationToken.None);

        Assert.Empty(Directory.GetFiles(_directory));
    }

    [Fact]
    public void A_file_that_cannot_be_read_is_not_overwritten()
    {
        // A person made a mistake in the file. The entries in it must not get lost.
        const string broken = "{ \"GET /orders\": [ \"sql: SELECT 1\", ] ";
        File.WriteAllText(PendingPath, broken);

        var pending = Instance();
        Report(pending, "SELECT * FROM A");
        pending.Write();

        Assert.Equal(broken, File.ReadAllText(PendingPath));
        Assert.Single(_logs.Errors);

        File.WriteAllText(PendingPath, "{ \"GET /orders\": [ \"sql: SELECT 1\" ] }");
        pending.Write();

        Assert.Equal(["GET /orders", Endpoint], ReadFile().Keys);
    }

    [Fact]
    public void An_app_can_bring_a_store_of_its_own()
    {
        var store = new MemoryStore();

        // Two instances of the app, each with its own services, and one store behind them.
        using var first = Services(store);
        using var second = Services(store);

        var one = first.GetRequiredService<PendingAccesses>();
        var two = second.GetRequiredService<PendingAccesses>();
        Report(one, "SELECT * FROM A");
        one.Write();
        Report(two, "SELECT * FROM B");
        two.Write();

        Assert.Same(store, first.GetRequiredService<IPendingStore>());
        Assert.Equal(["sql: SELECT * FROM A", "sql: SELECT * FROM B"], store.Content[Endpoint]);

        // The file store of the package is not used, also not with a path for it.
        Assert.Empty(Directory.GetFiles(_directory));
    }

    [Fact]
    public void A_store_that_fails_loses_no_access()
    {
        var store = new MemoryStore { Failures = 2 };
        var pending = Instance(store);

        Report(pending, "SELECT * FROM A");
        pending.Write();
        Report(pending, "SELECT * FROM B");
        pending.Write();
        Assert.Empty(store.Content);

        pending.Write();

        Assert.Equal(["sql: SELECT * FROM A", "sql: SELECT * FROM B"], store.Content[Endpoint]);
        Assert.Single(_logs.Errors);
    }

    [Fact]
    public void A_store_can_ask_for_the_change_twice()
    {
        // A store without a lock reads again when another instance was faster.
        var store = new MemoryStore { AsksTwice = true };
        var pending = Instance(store, limit: 2);

        Report(pending, "SELECT * FROM A");
        Report(pending, "SELECT * FROM B");
        pending.Write();

        Assert.Equal(["sql: SELECT * FROM A", "sql: SELECT * FROM B"], store.Content[Endpoint]);
    }

    [Fact]
    public void A_store_without_a_location_collects_nothing()
    {
        var store = new MemoryStore { Location = null };
        var pending = Instance(store);

        Report(pending, "SELECT * FROM A");
        pending.Write();

        Assert.Equal(0, store.Updates);
    }

    /// <summary>The collector of one instance, with a file store of its own for the shared file.</summary>
    private PendingAccesses Instance(
        EndpointProfile? profile = null, int limit = 1000, TimeSpan? lockTimeout = null, int? perEndpoint = null)
    {
        var options = Options.Create(new BehaviorLockOptions
        {
            PendingPath = PendingPath,
            PendingLimit = limit,
            PendingLimitPerEndpoint = perEndpoint,
        });
        var store = new JsonFilePendingStore(options, new ContentRoot(_directory))
        {
            // A slow test machine must not make a test fail that does not test the wait.
            LockTimeout = lockTimeout ?? TimeSpan.FromSeconds(30),
        };

        return new PendingAccesses(options, store, profile ?? new EndpointProfile(), _loggers.CreateLogger<PendingAccesses>());
    }

    private PendingAccesses Instance(IPendingStore store, int limit = 1000) => new(
        Options.Create(new BehaviorLockOptions { PendingLimit = limit }),
        store,
        new EndpointProfile(),
        _loggers.CreateLogger<PendingAccesses>());

    /// <summary>The services of an app that registers its own store before the guard.</summary>
    private ServiceProvider Services(IPendingStore store)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IHostEnvironment>(new ContentRoot(_directory));
        services.AddSingleton(store);
        services.AddBehaviorLock(options => options.PendingPath = PendingPath);
        return services.BuildServiceProvider();
    }

    private static void Report(PendingAccesses pending, string sql) =>
        pending.Report(new GuardViolation(Endpoint, ResourceAccess.Sql(sql), Blocked: false));

    private Dictionary<string, string[]> ReadFile() =>
        JsonSerializer.Deserialize<Dictionary<string, string[]>>(File.ReadAllText(PendingPath))!;

    /// <summary>
    /// A store as an app can write it, with the public types only. It stands for a database table or a
    /// cache that all instances reach.
    /// </summary>
    private sealed class MemoryStore : IPendingStore
    {
        private readonly Lock _lock = new();
        private SortedDictionary<string, string[]> _content = [];

        public string? Location { get; init; } = "memory";

        /// <summary>The number of next updates that fail, like a store that is down.</summary>
        public int Failures { get; set; }

        public bool AsksTwice { get; init; }

        public int Updates { get; private set; }

        public SortedDictionary<string, string[]> Content
        {
            get
            {
                lock (_lock)
                {
                    return _content;
                }
            }
        }

        public EndpointProfile Load()
        {
            lock (_lock)
            {
                return new EndpointProfile(_content);
            }
        }

        public void Update(Func<EndpointProfile, EndpointProfile?> change)
        {
            lock (_lock)
            {
                Updates++;
                if (Failures > 0)
                {
                    Failures--;
                    throw new InvalidOperationException("The store is down.");
                }

                var next = change(new EndpointProfile(_content));
                if (AsksTwice)
                {
                    next = change(new EndpointProfile(_content));
                }

                if (next is not null)
                {
                    _content = next.ToDictionary();
                }
            }
        }
    }
}
