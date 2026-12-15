using StackExchange.Redis;

namespace BehaviorLock.StackExchangeRedis.Tests;

/// <summary>A test that only runs when the environment variable holds the address of a Redis server.</summary>
public sealed class RealRedisFactAttribute : FactAttribute
{
    public RealRedisFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(RealRedisTests.Variable)))
        {
            Skip = $"Set {RealRedisTests.Variable} to the address of a Redis server to run this test. See docs/development.md.";
        }
    }
}

/// <summary>
/// The guard in front of the real client and a real server. The fake of the other tests cannot show that a
/// guarded object still works: that a command gets its answer, and that a blocked command changes nothing.
/// </summary>
public sealed class RealRedisTests : IAsyncLifetime
{
    public const string Variable = "BEHAVIORLOCK_TEST_REDIS";

    // The tests use only keys with this prefix, and delete them. Each test process has its own prefix:
    // the runs for two target frameworks use one server at the same time, and one run must not delete the
    // keys of the other. The prefix has only letters and a hyphen, so the key shape keeps it as a name.
    private static readonly string Prefix =
        "behaviorlock-test-" + new string(Random.Shared.GetItems<char>("abcdefghijklmnopqrstuvwxyz", 8));

    private readonly RecordingGuard _guard = new();
    private ConnectionMultiplexer _client = null!;
    private IConnectionMultiplexer _redis = null!;

    public async Task InitializeAsync()
    {
        if (Environment.GetEnvironmentVariable(Variable) is not { Length: > 0 } address)
        {
            return;
        }

        _client = await ConnectionMultiplexer.ConnectAsync(address);
        _redis = _client.WithBehaviorLock(_guard);
        await DeleteTestKeysAsync();
    }

    public async Task DisposeAsync()
    {
        if (_client is not null)
        {
            await DeleteTestKeysAsync();
            await _client.DisposeAsync();
        }
    }

    [RealRedisFact]
    public async Task Commands_get_their_answers_through_the_guard()
    {
        var db = _redis.GetDatabase();

        Assert.True(await db.StringSetAsync($"{Prefix}:user:1", "alice"));
        Assert.Equal("alice", await db.StringGetAsync($"{Prefix}:user:1"));
        Assert.Equal("alice", db.StringGet($"{Prefix}:user:1"));

        db.HashSet($"{Prefix}:product:5", [new HashEntry("name", "Laptop"), new HashEntry("price", 900)]);
        Assert.Equal(900, (int)db.HashGet($"{Prefix}:product:5", "price"));

        Assert.Equal(2, db.KeyDelete([$"{Prefix}:user:1", $"{Prefix}:product:5"]));

        Assert.Equal(
            [
                $"redis: StringSet {Prefix}:user:?",
                $"redis: StringGet {Prefix}:user:?",
                $"redis: StringGet {Prefix}:user:?",
                $"redis: HashSet {Prefix}:product:?",
                $"redis: HashGet {Prefix}:product:?",
                $"redis: KeyDelete {Prefix}:product:? {Prefix}:user:?",
            ],
            _guard.Accesses);
    }

    [RealRedisFact]
    public async Task A_batch_a_transaction_and_a_script_work_through_the_guard()
    {
        var db = _redis.GetDatabase();

        var batch = db.CreateBatch();
        var first = batch.StringSetAsync($"{Prefix}:batch:1", "a");
        var second = batch.StringSetAsync($"{Prefix}:batch:2", "b");
        batch.Execute();
        Assert.True(await first);
        Assert.True(await second);

        var transaction = db.CreateTransaction();
        transaction.AddCondition(Condition.KeyExists($"{Prefix}:batch:1"));
        var appended = transaction.StringAppendAsync($"{Prefix}:batch:1", "!");
        Assert.True(await transaction.ExecuteAsync());
        Assert.Equal(2, await appended);

        var value = await db.ScriptEvaluateAsync("return redis.call('GET', KEYS[1])", new RedisKey[] { $"{Prefix}:batch:1" });
        Assert.Equal("a!", (string?)value);

        var prepared = LuaScript.Prepare("return redis.call('GET', @key)");
        Assert.Equal("b", (string?)await db.ScriptEvaluateAsync(prepared, new { key = (RedisKey)$"{Prefix}:batch:2" }));

        Assert.Equal("a!", (string?)await db.ExecuteAsync("GET", (RedisKey)$"{Prefix}:batch:1"));

        Assert.Equal($"redis: StringSet {Prefix}:batch:?", _guard.Accesses[0]);
        Assert.Equal($"redis: StringAppend {Prefix}:batch:?", _guard.Accesses[2]);
        Assert.Matches($"^redis: ScriptEvaluate script:[0-9a-f]{{16}} {Prefix}:batch:\\?$", _guard.Accesses[3]);
        Assert.Matches($"^redis: ScriptEvaluate script:[0-9a-f]{{16}} {Prefix}:batch:\\?$", _guard.Accesses[4]);
        Assert.Equal($"redis: Execute GET {Prefix}:batch:?", _guard.Accesses[5]);
        Assert.Equal(6, _guard.Accesses.Count);
    }

    [RealRedisFact]
    public async Task A_message_arrives_through_a_guarded_subscriber()
    {
        var subscriber = _redis.GetSubscriber();
        var channel = RedisChannel.Literal($"{Prefix}:orders");
        var received = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);

        await subscriber.SubscribeAsync(channel, (_, message) => received.TrySetResult(message));
        await subscriber.PublishAsync(channel, "created");

        Assert.Equal("created", await received.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal([$"redis: Subscribe {Prefix}:orders", $"redis: Publish {Prefix}:orders"], _guard.Accesses);

        await subscriber.UnsubscribeAsync(channel);
    }

    [RealRedisFact]
    public async Task A_blocked_command_changes_nothing_on_the_server()
    {
        _guard.Block = access => access.Key.Contains("secret");
        var db = _redis.GetDatabase();

        Assert.Throws<GuardViolationException>(() => db.StringSet($"{Prefix}:secret", "x"));
        Assert.Throws<GuardViolationException>(() => { _ = db.StringSetAsync($"{Prefix}:secret", "x"); });

        var batch = db.CreateBatch();
        Assert.Throws<GuardViolationException>(() => { _ = batch.StringSetAsync($"{Prefix}:secret", "x"); });
        batch.Execute();

        // Asked without the guard.
        Assert.False(await _client.GetDatabase().KeyExistsAsync($"{Prefix}:secret"));
    }

    [RealRedisFact]
    public void A_server_command_is_checked_and_works()
    {
        var server = _redis.GetServers()[0];

        Assert.True(server.Ping() >= TimeSpan.Zero);
        Assert.True(server.Time() > new DateTime(2026, 1, 1));

        Assert.Equal(["redis: Ping", "redis: Time"], _guard.Accesses);
        Assert.Same(_redis, server.Multiplexer);
    }

    private async Task DeleteTestKeysAsync()
    {
        var db = _client.GetDatabase();
        foreach (var server in _client.GetServers())
        {
            await foreach (var key in server.KeysAsync(pattern: $"{Prefix}:*"))
            {
                await db.KeyDeleteAsync(key);
            }
        }
    }
}
