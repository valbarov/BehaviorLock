using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace BehaviorLock.Tests;

/// <summary>
/// Several hosts record in Learn mode at the same time and save to one profile file, as the test classes of one
/// test run do. A host is here a store of its own for the same file, as each host and each process has one.
/// The lock file works between two stores of one process in the same way as between two processes.
/// </summary>
public sealed class SharedProfileStoreTests : IDisposable
{
    private const string Endpoint = "GET /products";
    private const string Shape = "SELECT * FROM Products";

    private readonly string _directory = Directory.CreateTempSubdirectory("behaviorlock-").FullName;

    private string ProfilePath => Path.Combine(_directory, "behavior.lock.json");

    private string LockPath => ProfilePath + ".lock";

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public async Task Two_hosts_that_record_at_the_same_time_lose_nothing()
    {
        var requests = LegalRequests.All.ToArray();
        var first = requests.Where((_, index) => index % 2 == 0).ToArray();
        var second = requests.Where((_, index) => index % 2 == 1).ToArray();

        // Both hosts load the same start before either of them stops, like two test classes in parallel.
        var hosts = new[] { new GuardedApi(GuardMode.Learn, ProfilePath), new GuardedApi(GuardMode.Learn, ProfilePath) };
        var clients = hosts.Select(host => host.CreateClient()).ToArray();

        await Task.WhenAll(Replay(clients[0], first), Replay(clients[1], second));
        await Task.WhenAll(hosts.Select(host => host.DisposeAsync().AsTask()));

        // One host that sends all requests records the same endpoints.
        var alone = Path.Combine(_directory, "alone", "behavior.lock.json");
        await using (var host = new GuardedApi(GuardMode.Learn, alone))
        {
            await Replay(host.CreateClient(), requests);
        }

        Assert.Equal(ReadFile(alone).Keys.Order(), ReadFile(ProfilePath).Keys.Order());
        Assert.True(ReadFile(ProfilePath).ContainsKey("$database"));
    }

    [Fact]
    public void The_higher_limit_stays_whatever_host_saves_first()
    {
        Store().Save(Recording(ResourceAccess.Rows(Shape, 1000), ResourceAccess.ResponseSize(100)));
        Store().Save(Recording(ResourceAccess.Rows(Shape, 100), ResourceAccess.ResponseSize(10_000)));

        Assert.Equal(
            ["response: up to 10000 bytes", $"rows: up to 1000 from {Shape}"],
            ReadFile(ProfilePath)[Endpoint]);
    }

    [Fact]
    public void The_order_in_which_hosts_stop_does_not_change_the_file()
    {
        var first = Recording(ResourceAccess.Sql(Shape), ResourceAccess.Rows(Shape, 10), ResourceAccess.ResponseSize(1000));
        first.Allow("GET /users", ResourceAccess.Sql("SELECT * FROM Users"));
        first.AddDatabase("Microsoft.EntityFrameworkCore.Sqlite 11.0.0");

        var second = Recording(ResourceAccess.Sql("SELECT 1"), ResourceAccess.Rows(Shape, 100), ResourceAccess.ResponseSize(10));
        second.Allow("POST /orders", ResourceAccess.Sql("INSERT INTO Orders"));
        second.AddDatabase("Npgsql");

        var oneThenTwo = Path.Combine(_directory, "a", "behavior.lock.json");
        Store(oneThenTwo).Save(first);
        Store(oneThenTwo).Save(second);

        var twoThenOne = Path.Combine(_directory, "b", "behavior.lock.json");
        Store(twoThenOne).Save(second);
        Store(twoThenOne).Save(first);

        // One host that saw both recordings.
        var both = first.Copy();
        both.Merge(second);
        both.AddDatabase("Microsoft.EntityFrameworkCore.Sqlite 11.0.0");
        both.AddDatabase("Npgsql");
        var alone = Path.Combine(_directory, "c", "behavior.lock.json");
        Store(alone).Save(both);

        Assert.Equal(File.ReadAllText(alone), File.ReadAllText(oneThenTwo));
        Assert.Equal(File.ReadAllText(alone), File.ReadAllText(twoThenOne));
    }

    [Fact]
    public void A_recording_adds_to_the_file_and_keeps_its_old_entries()
    {
        // Learn mode adds to the profile that is there. A save does the same with the file as it is now.
        File.WriteAllText(ProfilePath, "{ \"GET /old\": [ \"sql: SELECT 1\" ] }");

        Store().Save(Recording(ResourceAccess.Sql(Shape)));

        Assert.Equal(["GET /old", Endpoint], ReadFile(ProfilePath).Keys);
    }

    [Fact]
    public async Task Many_hosts_that_save_at_the_same_time_leave_a_valid_file_with_every_entry()
    {
        const int hosts = 16;

        await Task.WhenAll(Enumerable.Range(0, hosts).Select(host => Task.Run(() =>
        {
            var recording = Recording(ResourceAccess.Rows(Shape, (host + 1) * 10));
            recording.Allow($"GET /host{host:00}", ResourceAccess.Sql($"SELECT {host}"));
            Store().Save(recording);
        })));

        var file = ReadFile(ProfilePath);
        Assert.Equal(hosts + 1, file.Count);
        Assert.Equal([$"rows: up to {hosts * 10} from {Shape}"], file[Endpoint]);

        // No temporary file stays behind.
        Assert.Equal([ProfilePath, LockPath], Directory.GetFiles(_directory).Order());
    }

    [Fact]
    public async Task A_reader_never_sees_a_half_written_file()
    {
        Store().Save(Recording(ResourceAccess.Sql(Shape)));

        using var stop = new CancellationTokenSource();
        var reads = 0;
        var reader = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                string text;
                try
                {
                    text = File.ReadAllText(ProfilePath);
                }
                catch (IOException)
                {
                    // On Windows the replace can make an open fail for a moment. That is not a partial file.
                    continue;
                }

                // Throws for a half-written file, and that fails the test.
                JsonSerializer.Deserialize<Dictionary<string, string[]>>(text);
                reads++;
                Thread.Sleep(1);
            }
        });

        // Each save makes the file larger, so a part of it is never valid JSON.
        for (var save = 0; save < 50; save++)
        {
            var recording = new EndpointProfile();
            recording.Allow($"GET /endpoint{save:00}", ResourceAccess.Sql(new string('x', 2000) + save));
            Store().Save(recording);
        }

        // A slow machine can finish the saves before the first read passes. A read of the last file still counts.
        SpinWait.SpinUntil(() => Volatile.Read(ref reads) > 0, TimeSpan.FromSeconds(10));

        await stop.CancelAsync();
        await reader;

        Assert.True(reads > 0);
        Assert.Equal(51, ReadFile(ProfilePath).Count);
    }

    [Fact]
    public void A_file_that_cannot_be_read_is_not_overwritten_and_the_error_names_it()
    {
        // A person made a mistake in the file. The entries in it must not get lost.
        const string broken = "{ \"GET /orders\": [ \"sql: SELECT 1\", ] ";
        File.WriteAllText(ProfilePath, broken);

        var exception = Assert.Throws<InvalidDataException>(() => Store().Save(Recording(ResourceAccess.Sql(Shape))));

        Assert.Contains(ProfilePath, exception.Message);
        Assert.Equal(broken, File.ReadAllText(ProfilePath));
    }

    [Fact]
    public void A_lock_that_cannot_be_taken_gives_an_error_that_names_the_file()
    {
        var store = Store(lockTimeout: TimeSpan.FromMilliseconds(100));

        using (new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            var exception = Assert.Throws<IOException>(() => store.Save(Recording(ResourceAccess.Sql(Shape))));

            Assert.Contains($"'{ProfilePath}'", exception.Message);
            Assert.False(File.Exists(ProfilePath));
        }

        // When the other host gives the lock back, the save works.
        store.Save(Recording(ResourceAccess.Sql(Shape)));
        Assert.Equal([$"sql: {Shape}"], ReadFile(ProfilePath)[Endpoint]);
    }

    [Fact]
    public async Task A_host_whose_save_fails_does_not_stop_quietly()
    {
        var host = new GuardedApi(GuardMode.Learn, ProfilePath);
        using var response = await host.CreateClient().GetAsync("/health");

        // Something broke the file while the host recorded.
        await File.WriteAllTextAsync(ProfilePath, "{ broken");

        var exception = await Assert.ThrowsAnyAsync<Exception>(() => host.DisposeAsync().AsTask());

        Assert.Contains(ProfilePath, exception.ToString());
        Assert.Equal("{ broken", await File.ReadAllTextAsync(ProfilePath));
    }

    [Fact]
    public async Task A_failed_save_is_not_tried_again_by_the_second_stop_of_the_host()
    {
        var store = new FailingStore();
        var root = new GuardedApi(GuardMode.Off, ProfilePath);
        var host = root.WithWebHostBuilder(builder => builder.ConfigureTestServices(services => services
            .Configure<BehaviorLockOptions>(options => options.Mode = GuardMode.Learn)
            .AddSingleton<IProfileStore>(store)));
        var lifecycle = host.Services.GetServices<IHostedService>().OfType<ProfileLifecycle>().Single();

        var first = await Assert.ThrowsAsync<IOException>(() => lifecycle.StopAsync(CancellationToken.None));
        var second = await Assert.ThrowsAsync<IOException>(() => lifecycle.StopAsync(CancellationToken.None));
        await Assert.ThrowsAnyAsync<Exception>(() => root.DisposeAsync().AsTask());

        // The caller of the first stop can already have deleted the directory when the second one runs.
        Assert.Same(first, second);
        Assert.Equal(1, store.Saves);
    }

    private static async Task Replay(HttpClient client, IEnumerable<KeyValuePair<string, Func<HttpClient, Task<HttpResponseMessage>>>> requests)
    {
        foreach (var (name, send) in requests)
        {
            using var response = await send(client);
            Assert.True(response.IsSuccessStatusCode, $"Legal request '{name}' failed with {(int)response.StatusCode}.");
        }
    }

    private static EndpointProfile Recording(params ResourceAccess[] accesses)
    {
        var profile = new EndpointProfile();
        foreach (var access in accesses)
        {
            profile.Allow(Endpoint, access);
        }

        return profile;
    }

    private JsonFileProfileStore Store(string? path = null, TimeSpan? lockTimeout = null) =>
        new(Options.Create(new BehaviorLockOptions { ProfilePath = path ?? ProfilePath }), new ContentRoot(_directory))
        {
            // A slow test machine must not make a test fail that does not test the wait.
            LockTimeout = lockTimeout ?? TimeSpan.FromSeconds(30),
        };

    private static Dictionary<string, string[]> ReadFile(string path) => WrittenFile.Read(path);

    private sealed class FailingStore : IProfileStore
    {
        private int _saves;

        public int Saves => Volatile.Read(ref _saves);

        public string Location => "a store that cannot save";

        public EndpointProfile Load() => new();

        public void Save(EndpointProfile profile)
        {
            Interlocked.Increment(ref _saves);
            throw new IOException("The save failed.");
        }
    }
}
