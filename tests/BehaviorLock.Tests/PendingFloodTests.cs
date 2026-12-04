using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BehaviorLock.Tests;

/// <summary>
/// An attack on one endpoint gives a new access with each attempt. It must not fill the pending file, or the
/// real gaps of the other endpoints are lost. Each endpoint has its own limit in the file, and what does not
/// fit is counted in the key <c>$dropped</c>.
/// </summary>
public sealed class PendingFloodTests : IDisposable
{
    private const string Attacked = "GET /search";
    private const string Other = "GET /orders/{id}";
    private const string Gap = "sql: SELECT * FROM Orders WHERE Id = ?";
    private const string FullEndpointWarning = "has reached its limit of 3 accesses";

    private readonly string _directory = Directory.CreateTempSubdirectory("behaviorlock-").FullName;
    private readonly CollectingLogs _logs = new();
    private readonly ILoggerFactory _loggers;

    public PendingFloodTests() => _loggers = LoggerFactory.Create(builder => builder.AddProvider(_logs));

    private string PendingPath => Path.Combine(_directory, "behavior.lock.pending.json");

    public void Dispose()
    {
        _loggers.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public void An_attack_on_one_endpoint_takes_only_its_part_of_the_file()
    {
        // The defaults: 1000 accesses in the file, 50 of them for one endpoint.
        var pending = Instance();

        for (var i = 0; i < 10_000; i++)
        {
            Attack(pending, i);
        }

        // The gap of another endpoint comes after the attack, and it is still written.
        pending.Report(new GuardViolation(Other, ResourceAccess.Sql("SELECT * FROM Orders WHERE Id = ?"), Blocked: false));
        pending.Write();

        var file = ReadFile();
        Assert.Equal(50, file[Attacked].Length);
        Assert.Equal([Gap], file[Other]);
        Assert.Equal(["GET /search: 9950 accesses"], file["$dropped"]);
    }

    [Fact]
    public void The_dropped_count_adds_up_and_counts_each_attempt()
    {
        var pending = Instance(limit: 100, perEndpoint: 5);

        for (var i = 0; i < 7; i++)
        {
            Attack(pending, i);
        }

        pending.Write();
        Assert.Equal(["GET /search: 2 accesses"], ReadFile()["$dropped"]);

        // The same attempt again is counted again: the guard does not keep what it drops.
        Attack(pending, 6);
        Attack(pending, 6);
        Attack(pending, 7);
        pending.Write();

        Assert.Equal(["GET /search: 5 accesses"], ReadFile()["$dropped"]);
        Assert.Equal(5, ReadFile()[Attacked].Length);
    }

    [Fact]
    public void A_file_without_drops_has_no_dropped_key()
    {
        var pending = Instance();
        Attack(pending, 1);
        pending.Write();

        Assert.Equal([Attacked], ReadFile().Keys);
    }

    [Fact]
    public void A_full_endpoint_is_logged_once()
    {
        var pending = Instance(limit: 100, perEndpoint: 3);

        for (var i = 0; i < 20; i++)
        {
            Attack(pending, i);
            pending.Report(new GuardViolation(Other, ResourceAccess.Sql($"SELECT * FROM T{i}"), Blocked: true));
        }

        var warnings = _logs.Warnings.Where(warning => warning.Contains(FullEndpointWarning)).ToArray();
        Assert.Equal(2, warnings.Length);
        Assert.Single(warnings, warning => warning.Contains($"'{Attacked}'"));
        Assert.Single(warnings, warning => warning.Contains($"'{Other}'"));

        // The file is not full, so its own warning does not come.
        Assert.DoesNotContain(_logs.Warnings, warning => warning.Contains("is full"));
    }

    [Fact]
    public void A_full_file_drops_the_accesses_of_every_endpoint_and_counts_them()
    {
        var pending = Instance(limit: 4, perEndpoint: 2);

        Attack(pending, 1);
        Attack(pending, 2);
        pending.Report(new GuardViolation("GET /a", ResourceAccess.Sql("SELECT 1"), Blocked: false));
        pending.Report(new GuardViolation("GET /a", ResourceAccess.Sql("SELECT 2"), Blocked: false));

        // The file is full, but this endpoint is not.
        pending.Report(new GuardViolation("GET /b", ResourceAccess.Sql("SELECT 3"), Blocked: false));
        pending.Write();

        var file = ReadFile();
        Assert.Equal(["$dropped", "GET /a", Attacked], file.Keys);
        Assert.Equal(["GET /b: 1 access"], file["$dropped"]);
        Assert.Single(_logs.Warnings, warning => warning.Contains("is full (4 accesses)"));
    }

    [Fact]
    public void A_limit_takes_one_place_whatever_its_numbers()
    {
        var pending = Instance(limit: 100, perEndpoint: 2);

        // Each request needs more rows. The limit stays one entry, with the highest number.
        for (var power = 1; power <= 15; power++)
        {
            pending.Report(new GuardViolation(Attacked, ResourceAccess.Rows("SELECT * FROM A", (long)Math.Pow(10, power)), Blocked: false));
        }

        Attack(pending, 1);

        // The endpoint is full now. A higher number for its limit still takes no new place, so it is kept.
        pending.Report(new GuardViolation(Attacked, ResourceAccess.Rows("SELECT * FROM A", 10_000_000_000_000_000), Blocked: false));
        pending.Write();

        var file = ReadFile();
        Assert.Equal(
            ["rows: up to 10000000000000000 from SELECT * FROM A", "sql: SELECT * FROM T1"],
            file[Attacked]);
        Assert.False(file.ContainsKey("$dropped"));
    }

    [Fact]
    public void Two_instances_keep_the_limit_of_an_endpoint_in_the_shared_file()
    {
        var first = Instance(limit: 100, perEndpoint: 5);
        var second = Instance(limit: 100, perEndpoint: 5);

        for (var i = 0; i < 7; i++)
        {
            Attack(first, i);
        }

        first.Write();

        // The second instance has not seen the file. It collects 5 new accesses and drops 2.
        for (var i = 100; i < 107; i++)
        {
            Attack(second, i);
        }

        second.Report(new GuardViolation(Other, ResourceAccess.Sql("SELECT * FROM Orders WHERE Id = ?"), Blocked: false));
        second.Write();

        var file = ReadFile();
        Assert.Equal(5, file[Attacked].Length);
        Assert.All(file[Attacked], entry => Assert.Matches(@"^sql: SELECT \* FROM T[0-4]$", entry));
        Assert.Equal([Gap], file[Other]);

        // 2 of the first instance, 2 of the second, and the 5 that did not fit in the file any more.
        Assert.Equal(["GET /search: 9 accesses"], file["$dropped"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_shared_file_has_the_same_size_and_count_in_each_order(bool firstWritesFirst)
    {
        var first = Instance(limit: 100, perEndpoint: 5);
        var second = Instance(limit: 100, perEndpoint: 5);

        for (var i = 0; i < 4; i++)
        {
            Attack(first, i);
            Attack(second, 100 + i);
        }

        (firstWritesFirst ? first : second).Write();
        (firstWritesFirst ? second : first).Write();

        var file = ReadFile();
        Assert.Equal(5, file[Attacked].Length);
        Assert.Equal(["GET /search: 3 accesses"], file["$dropped"]);
    }

    [Fact]
    public void A_store_that_asks_twice_counts_the_drops_once()
    {
        var store = new MemoryStore();
        var pending = new PendingAccesses(
            Options.Create(new BehaviorLockOptions { PendingLimit = 100, PendingLimitPerEndpoint = 2 }),
            store,
            new EndpointProfile(),
            NullLogger<PendingAccesses>.Instance);

        for (var i = 0; i < 5; i++)
        {
            Attack(pending, i);
        }

        pending.Write();

        Assert.Equal(KeyValuePair.Create(Attacked, 3L), Assert.Single(store.Dropped));
    }

    [Fact]
    public async Task A_file_of_version_0_3_0_is_read()
    {
        // Version 0.3.0 had one limit for the whole file, so an endpoint can have more accesses than the
        // limit of one endpoint. They stay: nothing pushes out an entry that is there.
        var old = new Dictionary<string, string[]>
        {
            [Attacked] = ["rows: up to 100 from SELECT * FROM A", "sql: SELECT * FROM T0", "sql: SELECT * FROM T1", "sql: SELECT * FROM T2"],
        };
        File.WriteAllText(PendingPath, JsonSerializer.Serialize(old));

        var pending = Instance(limit: 100, perEndpoint: 2);
        await pending.StartAsync(CancellationToken.None);

        // A known access is not new. A higher limit is kept. A new access does not fit.
        Attack(pending, 1);
        pending.Report(new GuardViolation(Attacked, ResourceAccess.Rows("SELECT * FROM A", 1000), Blocked: false));
        Attack(pending, 3);
        pending.Report(new GuardViolation(Other, ResourceAccess.Sql("SELECT * FROM Orders WHERE Id = ?"), Blocked: false));
        await pending.StopAsync(CancellationToken.None);

        var file = ReadFile();
        Assert.Equal(
            ["rows: up to 1000 from SELECT * FROM A", "sql: SELECT * FROM T0", "sql: SELECT * FROM T1", "sql: SELECT * FROM T2"],
            file[Attacked]);
        Assert.Equal([Gap], file[Other]);
        Assert.Equal(["GET /search: 1 access"], file["$dropped"]);
    }

    [Fact]
    public void The_dropped_key_is_not_an_endpoint_of_the_approved_file()
    {
        // A person copies the whole pending file to the approved file.
        var approvedPath = Path.Combine(_directory, "behavior.lock.approved.json");
        File.WriteAllText(approvedPath, """
            {
              "$dropped": [ "GET /search: 9950 accesses" ],
              "GET /orders/{id}": [ "sql: SELECT * FROM Orders WHERE Id = ?" ]
            }
            """);
        var approved = new ApprovedAccesses(
            Options.Create(new BehaviorLockOptions { ApprovedPath = approvedPath, Mode = GuardMode.Enforce }),
            new ContentRoot(_directory),
            NullLogger<ApprovedAccesses>.Instance);
        var profile = new EndpointProfile();

        approved.AddTo(profile);

        Assert.Equal([Other], profile.EndpointKeys);
        Assert.Equal([Gap], profile.ToDictionary()[Other]);
        Assert.Empty(profile.DroppedAccesses);
    }

    [Theory]
    [InlineData("GET /search", 9950L)]
    [InlineData("GET {controller=Home}/{action=Index}/{id?} (controller: Home, action: Secret)", 1L)]
    [InlineData("* /reports: 12", 3L)]
    public void A_dropped_line_gives_back_its_endpoint_and_count(string endpoint, long count)
    {
        var line = ProfileFile.FormatDropped(endpoint, count);

        Assert.True(ProfileFile.TryReadDropped(line, out var readEndpoint, out var readCount));
        Assert.Equal((endpoint, count), (readEndpoint, readCount));
    }

    [Fact]
    public void A_dropped_line_that_a_person_changed_is_left_out()
    {
        File.WriteAllText(PendingPath, """
            {
              "$dropped": [ "GET /search: many accesses", "GET /a: 3 accesses", null, "GET /b: 99999999999999999999 accesses" ]
            }
            """);

        var profile = ProfileFile.Read(PendingPath)!;

        Assert.Equal(KeyValuePair.Create("GET /a", 3L), Assert.Single(profile.DroppedAccesses));
        Assert.Equal(0, profile.EndpointCount);
    }

    [Fact]
    public void Each_dropped_access_is_counted_in_a_metric()
    {
        using var services = new ServiceCollection().AddMetrics().BuildServiceProvider();
        var meters = services.GetRequiredService<IMeterFactory>();
        using var counted = new CountedDrops(meters);
        var pending = Instance(limit: 3, perEndpoint: 2, meters);

        for (var i = 0; i < 3; i++)
        {
            Attack(pending, i);
        }

        pending.Report(new GuardViolation("GET /a", ResourceAccess.Sql("SELECT 1"), Blocked: false));
        pending.Report(new GuardViolation("GET /b", ResourceAccess.Sql("SELECT 2"), Blocked: false));

        Assert.Equal(
            [
                "1: behaviorlock.endpoint=GET /search, behaviorlock.limit=PendingLimitPerEndpoint",
                "1: behaviorlock.endpoint=GET /b, behaviorlock.limit=PendingLimit",
            ],
            counted.Items);
    }

    [Theory]
    [InlineData(1000, null, true)]
    [InlineData(1000, 1000, true)]
    [InlineData(1000, 1, true)]
    [InlineData(20, null, true)]
    [InlineData(1000, 1001, false)]
    [InlineData(1000, 0, false)]
    [InlineData(1000, -5, false)]
    [InlineData(0, null, false)]
    [InlineData(-1, null, false)]
    public void The_limits_of_the_pending_file_are_checked(int limit, int? perEndpoint, bool valid)
    {
        var options = new BehaviorLockOptions { PendingLimit = limit, PendingLimitPerEndpoint = perEndpoint };

        var result = new BehaviorLockOptionsValidator().Validate(null, options);

        Assert.Equal(valid, result.Succeeded);
    }

    [Fact]
    public void Without_a_value_the_limit_of_an_endpoint_is_never_over_the_limit_of_the_file()
    {
        Assert.Equal(50, new BehaviorLockOptions().PendingLimitPerEndpointOrDefault);
        Assert.Equal(20, new BehaviorLockOptions { PendingLimit = 20 }.PendingLimitPerEndpointOrDefault);
        Assert.Equal(300, new BehaviorLockOptions { PendingLimit = 5000, PendingLimitPerEndpoint = 300 }.PendingLimitPerEndpointOrDefault);
    }

    [Fact]
    public void A_wrong_limit_stops_the_app()
    {
        var services = new ServiceCollection();
        services.AddBehaviorLock(options => options.PendingLimitPerEndpoint = 2000);
        using var provider = services.BuildServiceProvider();

        var error = Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<BehaviorLockOptions>>().Value);
        Assert.Contains("PendingLimitPerEndpoint must be from 1 to PendingLimit (1000), but it is 2000", error.Message);
    }

    /// <summary>The collector of one instance, with a file store of its own for the shared file.</summary>
    private PendingAccesses Instance(int limit = 1000, int? perEndpoint = null, IMeterFactory? meters = null)
    {
        var options = Options.Create(new BehaviorLockOptions
        {
            PendingPath = PendingPath,
            PendingLimit = limit,
            PendingLimitPerEndpoint = perEndpoint,
        });
        var store = new JsonFilePendingStore(options, new ContentRoot(_directory)) { LockTimeout = TimeSpan.FromSeconds(30) };

        return new PendingAccesses(options, store, new EndpointProfile(), _loggers.CreateLogger<PendingAccesses>(), meters);
    }

    /// <summary>Each attempt of the attack has its own shape.</summary>
    private static void Attack(PendingAccesses pending, int attempt) =>
        pending.Report(new GuardViolation(Attacked, ResourceAccess.Sql($"SELECT * FROM T{attempt}"), Blocked: true));

    private Dictionary<string, string[]> ReadFile() =>
        JsonSerializer.Deserialize<Dictionary<string, string[]>>(File.ReadAllText(PendingPath))!;

    /// <summary>
    /// A store of an app, with the public types only. It keeps the dropped accesses next to the accesses, and
    /// it gives the change the same content twice, like a store that reads again after a conflict.
    /// </summary>
    private sealed class MemoryStore : IPendingStore
    {
        private SortedDictionary<string, string[]> _content = [];

        public string? Location => "memory";

        public IReadOnlyDictionary<string, long> Dropped { get; private set; } = new Dictionary<string, long>();

        public EndpointProfile Load() => Profile();

        public void Update(Func<EndpointProfile, EndpointProfile?> change)
        {
            change(Profile());
            if (change(Profile()) is { } next)
            {
                _content = next.ToDictionary();
                Dropped = next.DroppedAccesses;
            }
        }

        private EndpointProfile Profile()
        {
            var profile = new EndpointProfile(_content);
            foreach (var (endpoint, count) in Dropped)
            {
                profile.AddDroppedAccesses(endpoint, count);
            }

            return profile;
        }
    }

    /// <summary>Listens to the counter of dropped accesses of one meter factory.</summary>
    private sealed class CountedDrops : IDisposable
    {
        private readonly MeterListener _listener = new();

        public CountedDrops(IMeterFactory meters)
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Name == "behaviorlock.pending.dropped" && ReferenceEquals(instrument.Meter.Scope, meters))
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            {
                var sorted = tags.ToArray().Select(tag => $"{tag.Key}={tag.Value}").Order(StringComparer.Ordinal);
                Items.Enqueue($"{value}: {string.Join(", ", sorted)}");
            });
            _listener.Start();
        }

        public ConcurrentQueue<string> Items { get; } = new();

        public void Dispose() => _listener.Dispose();
    }
}
