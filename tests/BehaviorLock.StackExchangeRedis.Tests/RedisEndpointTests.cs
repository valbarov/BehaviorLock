using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace BehaviorLock.StackExchangeRedis.Tests;

/// <summary>
/// The whole path with the real guard: a test records the Redis commands of each endpoint into the profile
/// file, and Enforce mode then blocks a command that is not in it. The client is a fake.
/// </summary>
public sealed class RedisEndpointTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("behaviorlock-redis-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public async Task The_commands_of_an_endpoint_are_recorded_and_then_enforced()
    {
        await using (var recording = await Api.StartAsync(GuardMode.Learn, _directory))
        {
            await recording.Client.GetAsync("/cart/1");
            await recording.Client.GetAsync("/pages?key=page:1");
            await recording.Client.PostAsync("/cart/1/clear", null);
        }

        var profile = await File.ReadAllTextAsync(Path.Combine(_directory, "behavior.lock.json"));
        Assert.Contains("\"redis: StringGet user:?:cart\"", profile);
        Assert.Contains("\"redis: StringGet page:?\"", profile);
        Assert.Contains("\"redis: KeyDelete user:?:cart user:?:cart:total\"", profile);

        await using var api = await Api.StartAsync(GuardMode.Enforce, _directory);

        // Other users and other pages have the recorded shapes.
        Assert.Equal(HttpStatusCode.OK, (await api.Client.GetAsync("/cart/2")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await api.Client.GetAsync("/pages?key=page:77")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await api.Client.PostAsync("/cart/9/clear", null)).StatusCode);
        Assert.Empty(api.Violations);
        api.Calls.Clear();

        // The endpoint takes the key from the request. An attacker asks for a key of another kind.
        var attack = await api.Client.GetAsync("/pages?key=session:5f1c");

        Assert.Equal(HttpStatusCode.Forbidden, attack.StatusCode);
        Assert.DoesNotContain("StringGetAsync", api.Calls);
        var violation = Assert.Single(api.Violations);
        Assert.Equal("GET /pages", violation.Endpoint);
        Assert.Equal("redis: StringGet session:?", violation.Access.ToString());
        Assert.True(violation.Blocked);
    }

    [Fact]
    public async Task An_endpoint_cannot_use_the_command_of_another_endpoint()
    {
        await using (var recording = await Api.StartAsync(GuardMode.Learn, _directory))
        {
            await recording.Client.GetAsync("/cart/1");
            await recording.Client.PostAsync("/cart/1/clear", null);
        }

        await using var api = await Api.StartAsync(GuardMode.Enforce, _directory);
        api.Calls.Clear();

        // A debug switch that no test used: the read endpoint deletes.
        var response = await api.Client.GetAsync("/cart/1?reset=true");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.DoesNotContain("KeyDelete", api.Calls);
        Assert.Equal("redis: KeyDelete user:?:cart", Assert.Single(api.Violations).Access.ToString());
    }

    [Fact]
    public async Task Audit_mode_reports_the_command_and_lets_it_run()
    {
        await using (var recording = await Api.StartAsync(GuardMode.Learn, _directory))
        {
            await recording.Client.GetAsync("/pages?key=page:1");
        }

        await using var api = await Api.StartAsync(GuardMode.Audit, _directory);
        api.Calls.Clear();

        var response = await api.Client.GetAsync("/pages?key=session:5f1c");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("StringGetAsync", api.Calls);
        Assert.False(Assert.Single(api.Violations).Blocked);
    }

    [Fact]
    public async Task A_command_outside_a_request_is_checked_only_inside_a_scope()
    {
        // Enforce mode does not start without a profile.
        await File.WriteAllTextAsync(
            Path.Combine(_directory, "behavior.lock.json"), """{ "GET /cart/{user}": [ "redis: StringGet user:?:cart" ] }""");

        await using var api = await Api.StartAsync(GuardMode.Enforce, _directory);
        var db = api.Redis.GetDatabase();

        // Startup code and a job without a scope.
        db.StringSet("warmup:1", "x");
        Assert.Empty(api.Violations);

        using (api.Services.GetRequiredService<GuardScopes>().Begin("job warmup"))
        {
            Assert.Throws<GuardViolationException>(() => db.StringSet("warmup:1", "x"));
        }

        Assert.Equal("job warmup", Assert.Single(api.Violations).Endpoint);
    }

    /// <summary>A small API on a test server. Its Redis client is a fake behind the guard.</summary>
    private sealed class Api : IAsyncDisposable, IViolationSink
    {
        private WebApplication _app = null!;

        public HttpClient Client { get; private set; } = null!;

        public IServiceProvider Services => _app.Services;

        public IConnectionMultiplexer Redis => _app.Services.GetRequiredService<IConnectionMultiplexer>();

        /// <summary>The methods that reached the client.</summary>
        public List<string> Calls { get; } = [];

        public ConcurrentQueue<GuardViolation> Violations { get; } = new();

        public void Report(GuardViolation violation) => Violations.Enqueue(violation);

        public static async Task<Api> StartAsync(GuardMode mode, string directory)
        {
            var api = new Api();
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = directory });
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            builder.Services.AddBehaviorLock(options =>
            {
                options.Mode = mode;
                options.ProfilePath = "behavior.lock.json";
            });
            builder.Services.AddSingleton<IViolationSink>(api);

            // The registration of a real app, with a fake in the place of ConnectionMultiplexer.Connect.
            builder.Services.AddSingleton(services =>
                FakeRedis.Create<IConnectionMultiplexer>(api.Calls).WithBehaviorLock(services));

            var app = builder.Build();
            app.UseBehaviorLock();

            app.MapGet("/cart/{user}", (string user, bool? reset, IConnectionMultiplexer redis) =>
            {
                var db = redis.GetDatabase();
                if (reset == true)
                {
                    db.KeyDelete($"user:{user}:cart");
                }

                db.StringGet($"user:{user}:cart");
                return "ok";
            });

            app.MapPost("/cart/{user}/clear", (string user, IConnectionMultiplexer redis) =>
            {
                redis.GetDatabase().KeyDelete([$"user:{user}:cart", $"user:{user}:cart:total"]);
                return "ok";
            });

            // The key comes from the request, like a table name that comes from the request.
            app.MapGet("/pages", async (string key, IConnectionMultiplexer redis) =>
            {
                await redis.GetDatabase().StringGetAsync(key);
                return "ok";
            });

            await app.StartAsync();
            api._app = app;
            api.Client = app.GetTestClient();
            return api;
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
