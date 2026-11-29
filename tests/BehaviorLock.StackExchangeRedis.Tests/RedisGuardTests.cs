using System.Reflection;
using StackExchange.Redis;

namespace BehaviorLock.StackExchangeRedis.Tests;

/// <summary>
/// The guarded multiplexer checks each command of its databases, batches, transactions, subscribers and
/// servers before it reaches the client. These tests use a fake client, so they need no server.
/// </summary>
public sealed class RedisGuardTests
{
    private readonly RecordingGuard _guard = new();
    private readonly IConnectionMultiplexer _client = FakeRedis.Create<IConnectionMultiplexer>();
    private readonly IConnectionMultiplexer _redis;

    public RedisGuardTests() => _redis = _client.WithBehaviorLock(_guard);

    private List<string> Calls => FakeRedis.Of(_client).Calls;

    private IDatabase Database
    {
        get
        {
            var database = _redis.GetDatabase();
            Calls.Clear();
            return database;
        }
    }

    [Fact]
    public async Task An_access_has_the_name_of_the_method_and_the_shape_of_the_key()
    {
        var db = Database;

        db.StringGet("user:42");
        await db.StringGetAsync("user:7");
        db.StringSet("user:42:cart", "milk");
        db.HashSet("product:5", "name", "Laptop");
        db.Ping();

        Assert.Equal(
            ["redis: StringGet user:?", "redis: StringGet user:?", "redis: StringSet user:?:cart", "redis: HashSet product:?", "redis: Ping"],
            _guard.Accesses);
        Assert.Equal(["StringGet", "StringGetAsync", "StringSet", "HashSet", "Ping"], Calls);
    }

    [Fact]
    public void A_list_of_keys_gives_each_shape_once_in_a_fixed_order()
    {
        var db = Database;

        db.KeyDelete(["session:1", "session:2", "lock:orders"]);
        db.KeyDelete(["lock:orders", "session:9"]);
        db.KeyDelete(Array.Empty<RedisKey>());

        Assert.Equal(["redis: KeyDelete lock:orders session:?", "redis: KeyDelete lock:orders session:?", "redis: KeyDelete"], _guard.Accesses);
    }

    [Fact]
    public void Each_parameter_with_a_key_is_part_of_the_access()
    {
        var db = Database;

        db.SortedSetCombineAndStore(SetOperation.Union, "rank:all", ["rank:1", "rank:2"]);
        db.KeyRename("draft:5", "page:5");
        db.StringSet([new KeyValuePair<RedisKey, RedisValue>("a:1", "x"), new KeyValuePair<RedisKey, RedisValue>("b:2", "y")]);
        db.StreamRead([new StreamPosition("events:1", "0-0"), new StreamPosition("audit:2", "0-0")]);

        Assert.Equal(
            [
                "redis: SortedSetCombineAndStore rank:all rank:?",
                "redis: KeyRename draft:? page:?",
                "redis: StringSet a:? b:?",
                "redis: StreamRead audit:? events:?",
            ],
            _guard.Accesses);
    }

    [Fact]
    public void A_raw_command_gives_its_name_and_the_keys_that_are_passed_as_keys()
    {
        var db = Database;

        db.Execute("get", (RedisKey)"user:42");
        db.Execute("FLUSHALL");
        db.Execute("set", new object[] { (RedisKey)"user:42", "value" }, CommandFlags.None);

        // A key that is passed as a text is a value for the client too, so the guard cannot see it.
        db.Execute("GET", "user:42");

        // A command name with a space is one command for the server, so it is one name here.
        db.Execute("config set", "dir", "/tmp");

        Assert.Equal(
            ["redis: Execute GET user:?", "redis: Execute FLUSHALL", "redis: Execute SET user:?", "redis: Execute GET", "redis: Execute CONFIG?SET"],
            _guard.Accesses);
    }

    [Fact]
    public void A_script_gives_a_part_of_its_hash_so_another_script_is_another_access()
    {
        var db = Database;

        db.ScriptEvaluate("return redis.call('GET', KEYS[1])", new RedisKey[] { "lock:1" });
        db.ScriptEvaluate("return redis.call('GET', KEYS[1])", new RedisKey[] { "lock:2" });
        db.ScriptEvaluate("return redis.call('FLUSHALL')", new RedisKey[] { "lock:1" });
        db.ScriptEvaluate(new byte[] { 0x0a, 0xff }, new RedisKey[] { "lock:1" });

        Assert.Equal(4, _guard.Accesses.Count);
        Assert.Matches("^redis: ScriptEvaluate script:[0-9a-f]{16} lock:\\?$", _guard.Accesses[0]);
        Assert.Equal(_guard.Accesses[0], _guard.Accesses[1]);
        Assert.NotEqual(_guard.Accesses[0], _guard.Accesses[2]);
        Assert.Equal("redis: ScriptEvaluate sha1:0aff lock:?", _guard.Accesses[3]);
    }

    [Fact]
    public void A_prepared_script_gives_its_hash_and_the_keys_of_its_parameters()
    {
        var db = Database;
        var script = LuaScript.Prepare("return redis.call('GET', @key)");

        db.ScriptEvaluate(script, new { key = (RedisKey)"lock:1", other = "value" });
        db.ScriptEvaluate(script, new { key = (RedisKey)"admin:token", other = "value" });

        Assert.Matches("^redis: ScriptEvaluate script:[0-9a-f]{16} lock:\\?$", _guard.Accesses[0]);
        Assert.EndsWith(" admin:token", _guard.Accesses[1]);
    }

#if REDIS_3
    [Fact]
    public void The_keys_of_a_memory_block_are_part_of_the_access()
    {
        var db = Database;

        db.ScriptEvaluateResp("return 1", new RedisKey[] { "lock:1" }.AsMemory(), ReadOnlyMemory<RedisValue>.Empty, CommandFlags.None);
        db.ExecuteResp("get", new RedisKeyOrValue[] { (RedisKey)"user:42", (RedisValue)"value" }.AsMemory(), CommandFlags.None);

        Assert.Matches("^redis: ScriptEvaluateResp script:[0-9a-f]{16} lock:\\?$", _guard.Accesses[0]);
        Assert.Equal("redis: ExecuteResp GET user:?", _guard.Accesses[1]);
    }
#endif

    [Fact]
    public void A_blocked_command_throws_and_never_reaches_the_client()
    {
        _guard.Block = access => access.Key.Contains("admin");
        var db = Database;

        db.StringGet("page:1");
        var exception = Assert.Throws<GuardViolationException>(() => db.StringGet("admin:token"));

        Assert.Equal(new ResourceAccess("redis", "StringGet admin:token"), exception.Violation.Access);
        Assert.Equal(["StringGet"], Calls);
    }

    [Fact]
    public void A_blocked_command_of_an_async_method_throws_at_the_call()
    {
        // A task that nobody awaits would hide the exception. So the call itself throws.
        _guard.Block = _ => true;
        var db = Database;

        Assert.Throws<GuardViolationException>(() => { _ = db.StringGetAsync("admin:token"); });
        Assert.Empty(Calls);
    }

    [Fact]
    public void An_inactive_guard_costs_no_work_and_passes_every_command_on()
    {
        var shaped = 0;
        var redis = _client.WithBehaviorLock(_guard, new RedisGuardOptions { KeyShape = key => { shaped++; return key; } });
        _guard.IsActive = false;

        redis.GetDatabase().StringGet("user:42");

        Assert.Empty(_guard.Accesses);
        Assert.Equal(0, shaped);
        Assert.Contains("StringGet", Calls);
    }

    [Fact]
    public void The_app_can_set_its_own_key_shape()
    {
        var redis = _client.WithBehaviorLock(_guard, new RedisGuardOptions { KeyShape = key => key.Split(':')[0] + ":*" });

        redis.GetDatabase().StringGet("user:alice:cart");

        Assert.Equal(["redis: StringGet user:*"], _guard.Accesses);
    }

    [Fact]
    public async Task A_batch_and_a_transaction_check_each_command_when_it_is_added()
    {
        var db = Database;

        var batch = db.CreateBatch();
        _ = batch.StringSetAsync("user:1", "x");
        batch.Execute();

        var transaction = db.CreateTransaction();
        transaction.AddCondition(Condition.KeyNotExists("order:1"));
        _ = transaction.HashSetAsync("order:1", "total", 5);
        transaction.Execute();
        await transaction.ExecuteAsync();

        // To send a batch or a transaction is no command of its own.
        Assert.Equal(["redis: StringSet user:?", "redis: HashSet order:?"], _guard.Accesses);
        Assert.Equal(
            ["CreateBatch", "StringSetAsync", "Execute", "CreateTransaction", "AddCondition", "HashSetAsync", "Execute", "ExecuteAsync"],
            Calls);
    }

    [Fact]
    public void A_blocked_command_is_not_added_to_a_batch()
    {
        _guard.Block = _ => true;
        var batch = Database.CreateBatch();
        Calls.Clear();

        Assert.Throws<GuardViolationException>(() => { _ = batch.KeyDeleteAsync("user:1"); });
        Assert.Empty(Calls);
    }

    [Fact]
    public void A_subscriber_checks_the_channel()
    {
        var subscriber = _redis.GetSubscriber();

        subscriber.Publish(RedisChannel.Literal("orders:created"), "5");
        subscriber.Subscribe(RedisChannel.Literal("orders:42"), (_, _) => { });

        Assert.Equal(["redis: Publish orders:created", "redis: Subscribe orders:?"], _guard.Accesses);
    }

    [Fact]
    public void A_server_checks_each_command_by_its_name()
    {
        var server = _redis.GetServers()[0];
        var other = _redis.GetServer("localhost", 6379);

        server.FlushDatabase();
        other.ConfigSet("dir", "/tmp");
        server.Execute("debug", "sleep", "1");

        Assert.Equal(["redis: FlushDatabase", "redis: ConfigSet", "redis: Execute DEBUG"], _guard.Accesses);
    }

    [Fact]
    public void The_multiplexer_itself_is_not_checked()
    {
        _guard.Block = _ => true;

        _redis.GetDatabase();
        _redis.GetStatus();
        _redis.ConnectionFailed += (_, _) => { };
        _redis.Dispose();

        Assert.Empty(_guard.Accesses);
        Assert.Equal(["GetDatabase", "GetStatus", "Dispose"], Calls);
    }

    [Fact]
    public void A_guarded_object_gives_back_the_guarded_multiplexer()
    {
        // Else the property would be a way around the guard.
        Assert.Same(_redis, _redis.GetDatabase().Multiplexer);
        Assert.Same(_redis, _redis.GetDatabase().CreateBatch().Multiplexer);
        Assert.Same(_redis, _redis.GetSubscriber().Multiplexer);
        Assert.Same(_redis, _redis.GetServers()[0].Multiplexer);
    }

    [Fact]
    public void A_multiplexer_is_guarded_only_once()
    {
        Assert.Same(_redis, _redis.WithBehaviorLock(_guard));
    }

    [Fact]
    public void A_single_database_can_be_guarded()
    {
        var client = FakeRedis.Create<IDatabase>();
        var db = client.WithBehaviorLock(_guard);

        db.StringGet("user:42");
        db.CreateBatch().StringGetAsync("user:43");

        Assert.Equal(["redis: StringGet user:?", "redis: StringGet user:?"], _guard.Accesses);
        Assert.Same(db, db.WithBehaviorLock(_guard));
    }

    [Fact]
    public void An_exception_of_the_client_arrives_as_it_is()
    {
        // Not inside a TargetInvocationException: the code of the app catches the exceptions of the client.
        var failing = FakeRedis.Create<IDatabase>();
        FakeRedis.Of(failing).Failure = new TimeoutException("no answer");

        var exception = Assert.Throws<TimeoutException>(() => failing.WithBehaviorLock(_guard).StringGet("user:42"));

        Assert.Equal("no answer", exception.Message);
    }

    /// <summary>
    /// Calls every method of every interface of the client that the tests run with. So a later version of
    /// the client with a method that the guard cannot handle fails here, and not in an app.
    /// </summary>
    [Theory]
    [InlineData(typeof(IDatabase))]
    [InlineData(typeof(IBatch))]
    [InlineData(typeof(ITransaction))]
    [InlineData(typeof(ISubscriber))]
    [InlineData(typeof(IServer))]
    [InlineData(typeof(IConnectionMultiplexer))]
    public void Every_method_of_the_client_passes_the_guard(Type type)
    {
        var guarded = GuardedObject(type);
        var fake = FakeRedis.Of(_client);
        var methods = type.GetInterfaces().Append(type).SelectMany(parent => parent.GetMethods()).ToList();
        var checkedMethods = 0;

        Assert.NotEmpty(methods);

        foreach (var declared in methods)
        {
            var method = declared.IsGenericMethodDefinition ? declared.MakeGenericMethod(typeof(int)) : declared;
            var parameters = method.GetParameters();
            var args = parameters
                .Select(parameter => fake.ValueOf(parameter.ParameterType.IsByRef ? parameter.ParameterType.GetElementType()! : parameter.ParameterType))
                .ToArray();

            Calls.Clear();
            _guard.Accesses.Clear();

            try
            {
                method.Invoke(guarded, args);
            }
            catch (TargetInvocationException problem)
            {
                Assert.Fail($"{declared.DeclaringType!.Name}.{declared.Name} failed: {problem.InnerException}");
            }

            // Every call reaches the client once, whatever the guard does with it.
            if (!method.IsSpecialName)
            {
                Assert.Equal([method.Name], Calls);
            }

            if (_guard.Accesses.Count == 0)
            {
                continue;
            }

            checkedMethods++;
            var access = Assert.Single(_guard.Accesses);
            var name = method.Name.EndsWith("Async", StringComparison.Ordinal) ? method.Name[..^5] : method.Name;
            Assert.True(access == $"redis: {name}" || access.StartsWith($"redis: {name} ", StringComparison.Ordinal), $"{method.Name}: {access}");

            // No method with a key gets an access without the key. The key of the test is empty.
            if (parameters.Any(parameter => parameter.ParameterType == typeof(RedisKey) || parameter.ParameterType == typeof(RedisChannel)))
            {
                Assert.True(access.Contains(" (empty)", StringComparison.Ordinal) || access.Contains(" ?", StringComparison.Ordinal), $"{method.Name}: {access}");
            }
        }

        if (type == typeof(IConnectionMultiplexer))
        {
            Assert.Equal(0, checkedMethods);
        }
        else
        {
            // Almost every method of the other interfaces is a command.
            Assert.True(checkedMethods > methods.Count / 2, $"{checkedMethods} of {methods.Count} methods were checked");
        }
    }

    [Theory]
    [InlineData(typeof(IDatabase))]
    [InlineData(typeof(IBatch))]
    [InlineData(typeof(ITransaction))]
    [InlineData(typeof(ISubscriber))]
    [InlineData(typeof(IServer))]
    public void Only_the_known_methods_send_no_command(Type type)
    {
        // A method that is not checked is a way around the guard. So the list is short and fixed.
        string[] known = ["Wait", "WaitAll", "TryWait", "IsConnected", "CreateBatch", "CreateTransaction", "AddCondition"];

        var guarded = GuardedObject(type);
        var fake = FakeRedis.Of(_client);
        var notChecked = new SortedSet<string>();

        foreach (var declared in type.GetInterfaces().Append(type).SelectMany(parent => parent.GetMethods()).Where(method => !method.IsSpecialName))
        {
            var method = declared.IsGenericMethodDefinition ? declared.MakeGenericMethod(typeof(int)) : declared;
            var args = method.GetParameters()
                .Select(parameter => fake.ValueOf(parameter.ParameterType.IsByRef ? parameter.ParameterType.GetElementType()! : parameter.ParameterType))
                .ToArray();

            _guard.Accesses.Clear();
            method.Invoke(guarded, args);

            if (_guard.Accesses.Count == 0)
            {
                notChecked.Add(method.Name.EndsWith("Async", StringComparison.Ordinal) ? method.Name[..^5] : method.Name);
            }
        }

        // Execute without a command name sends a batch or a transaction.
        notChecked.Remove(type == typeof(IBatch) || type == typeof(ITransaction) ? "Execute" : "");
        Assert.Subset(new SortedSet<string>(known), notChecked);
    }

    /// <summary>
    /// An object of the client that comes out of a guarded object must be guarded too, or it is a way around
    /// the guard. A later version of the client with a new way to get such an object fails here.
    /// </summary>
    [Theory]
    [InlineData(typeof(IDatabase))]
    [InlineData(typeof(IBatch))]
    [InlineData(typeof(ITransaction))]
    [InlineData(typeof(ISubscriber))]
    [InlineData(typeof(IServer))]
    [InlineData(typeof(IConnectionMultiplexer))]
    public void Every_object_that_can_send_a_command_comes_back_guarded(Type type)
    {
        string[] senders = ["IConnectionMultiplexer", "IRedis", "IRedisAsync", "IDatabase", "IDatabaseAsync", "IBatch", "ITransaction", "ITransactionAsync", "ISubscriber", "IServer"];
        bool IsSender(Type candidate) => candidate.IsInterface && candidate.Assembly == typeof(IDatabase).Assembly && senders.Contains(candidate.Name);
        bool Mentions(Type candidate) =>
            IsSender(candidate) ||
            (candidate.HasElementType && Mentions(candidate.GetElementType()!)) ||
            (candidate.IsGenericType && candidate.GetGenericArguments().Any(Mentions));

        // The test must also see an interface of a later version that sends commands and is not in the list above.
        var unknown = typeof(IDatabase).Assembly.GetExportedTypes()
            .Where(candidate => candidate.IsInterface && !IsSender(candidate) && candidate.GetInterfaces().Any(parent => parent.Name is "IRedisAsync" or "IRedis"))
            .Select(candidate => candidate.Name);
        Assert.Empty(unknown);

        var guarded = GuardedObject(type);
        var fake = FakeRedis.Of(_client);
        var found = 0;

        foreach (var method in type.GetInterfaces().Append(type).SelectMany(parent => parent.GetMethods()).Where(method => Mentions(method.ReturnType)))
        {
            var args = method.GetParameters().Select(parameter => fake.ValueOf(parameter.ParameterType)).ToArray();
            var result = method.Invoke(guarded, args);
            found++;

            if (IsSender(method.ReturnType))
            {
                Assert.True(result is RedisGuardProxy, $"{method.Name} returns an object without the guard");
            }
            else if (method.ReturnType.IsArray && IsSender(method.ReturnType.GetElementType()!))
            {
                Assert.All((object[])result!, item => Assert.IsAssignableFrom<RedisGuardProxy>(item));
            }
            else
            {
                Assert.Fail($"{method.Name} returns {method.ReturnType}. The guard does not know this way to return an object of the client.");
            }
        }

        Assert.True(found > 0);
    }

    private object GuardedObject(Type type)
    {
        if (type == typeof(IConnectionMultiplexer))
        {
            return _redis;
        }

        if (type == typeof(ISubscriber))
        {
            return _redis.GetSubscriber();
        }

        if (type == typeof(IServer))
        {
            return _redis.GetServers()[0];
        }

        var database = _redis.GetDatabase();
        return type == typeof(IBatch) ? database.CreateBatch()
            : type == typeof(ITransaction) ? database.CreateTransaction()
            : database;
    }
}
