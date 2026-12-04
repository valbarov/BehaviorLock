using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BehaviorLock.Tests;

/// <summary>
/// The guard needs the endpoint of the request, so it must run after routing. When routing runs after it,
/// the guard checks nothing. It cannot see this before a request has run, so it logs an error once.
/// A request that no route takes, like a 404, is normal and gives no log.
/// </summary>
public sealed class MiddlewareOrderTests
{
    private const string OrderError = "routing chose it after the guard had run";
    private const string NoRouteWarning = "it has no route pattern";

    // The profile has the endpoint, so Enforce mode can start. It allows no access.
    private const string Profile = """{ "GET /hello": [] }""";

    [Theory]
    [InlineData(GuardMode.Learn)]
    [InlineData(GuardMode.Audit)]
    [InlineData(GuardMode.Enforce)]
    public async Task The_guard_before_routing_logs_an_error_once(GuardMode mode)
    {
        await using var api = await OrderApi.StartAsync(mode, app =>
        {
            app.UseBehaviorLock();
            app.UseRouting();
        });

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal("hello", await api.Client.GetStringAsync("/hello"));
        }

        var error = Assert.Single(api.Logs.Errors, text => text.Contains(OrderError));
        Assert.Contains("'GET /hello'", error);
        Assert.Contains("Call UseBehaviorLock after UseRouting", error);
    }

    [Fact]
    public async Task The_guard_before_routing_checks_nothing_also_in_enforce_mode()
    {
        await using var api = await OrderApi.StartAsync(GuardMode.Enforce, app =>
        {
            app.UseBehaviorLock();
            app.UseRouting();
        });

        // The access is not in the profile, but no guard context is open.
        var response = await api.Client.GetAsync("/touch");

        Assert.Equal(StatusCodes.Status200OK, (int)response.StatusCode);
        Assert.Empty(api.Violations.Items);
        Assert.Single(api.Logs.Errors, text => text.Contains(OrderError));
    }

    [Fact]
    public async Task An_endpoint_that_throws_still_gives_the_error()
    {
        await using var api = await OrderApi.StartAsync(GuardMode.Audit, app =>
        {
            app.UseBehaviorLock();
            app.UseRouting();
        });

        // The test server gives the exception of the app to the client.
        await Assert.ThrowsAnyAsync<Exception>(() => api.Client.GetAsync("/throw"));

        Assert.Single(api.Logs.Errors, text => text.Contains(OrderError));
    }

    [Fact]
    public async Task Middleware_after_the_guard_that_runs_the_request_again_gives_the_error()
    {
        // The page for the 404 is routed again, after the guard. So the guard does not check that page.
        await using var api = await OrderApi.StartAsync(GuardMode.Audit, app =>
        {
            app.UseBehaviorLock();
            app.UseStatusCodePagesWithReExecute("/error/{0}");
        });

        Assert.Equal("error 404", await (await api.Client.GetAsync("/nope")).Content.ReadAsStringAsync());

        var error = Assert.Single(api.Logs.Errors, text => text.Contains(OrderError));
        Assert.Contains("'GET /error/{code}'", error);
    }

    [Fact]
    public async Task Middleware_before_the_guard_that_runs_the_request_again_logs_nothing()
    {
        await using var api = await OrderApi.StartAsync(GuardMode.Audit, app =>
        {
            app.UseStatusCodePagesWithReExecute("/error/{0}");
            app.UseBehaviorLock();
        });

        Assert.Equal("error 404", await (await api.Client.GetAsync("/nope")).Content.ReadAsStringAsync());

        Assert.Empty(api.Logs.Errors);
    }

    [Fact]
    public async Task The_guard_after_routing_logs_nothing()
    {
        await using var api = await OrderApi.StartAsync(GuardMode.Enforce, app =>
        {
            app.UseRouting();
            app.UseBehaviorLock();
        });

        Assert.Equal("hello", await api.Client.GetStringAsync("/hello"));
        Assert.Equal(StatusCodes.Status403Forbidden, (int)(await api.Client.GetAsync("/touch")).StatusCode);

        Assert.Empty(api.Logs.Errors);
    }

    [Fact]
    public async Task The_routing_that_the_app_adds_by_itself_runs_before_the_guard()
    {
        // WebApplication runs routing first when the app does not call UseRouting.
        await using var api = await OrderApi.StartAsync(GuardMode.Enforce, app => app.UseBehaviorLock());

        Assert.Equal("hello", await api.Client.GetStringAsync("/hello"));
        Assert.Equal(StatusCodes.Status403Forbidden, (int)(await api.Client.GetAsync("/touch")).StatusCode);

        Assert.Empty(api.Logs.Errors);
    }

    [Fact]
    public async Task A_request_that_no_endpoint_takes_logs_nothing()
    {
        await using var api = await OrderApi.StartAsync(GuardMode.Enforce, app =>
        {
            app.UseRouting();
            app.UseBehaviorLock();
        });

        // No route, a wrong method, and a wrong content type.
        Assert.Equal(StatusCodes.Status404NotFound, (int)(await api.Client.GetAsync("/nope")).StatusCode);
        Assert.Equal(
            StatusCodes.Status405MethodNotAllowed,
            (int)(await api.Client.DeleteAsync("/hello")).StatusCode);
        Assert.Equal(
            StatusCodes.Status415UnsupportedMediaType,
            (int)(await api.Client.PostAsync("/json", new StringContent("text"))).StatusCode);

        Assert.Empty(api.Logs.Errors);
        Assert.DoesNotContain(api.Logs.Warnings, text => text.Contains(NoRouteWarning));
    }

    [Fact]
    public async Task An_endpoint_without_a_route_gives_a_warning_once()
    {
        await using var api = await OrderApi.StartAsync(GuardMode.Enforce, app =>
        {
            app.UseRouting();

            // Stands for middleware that sets an endpoint of its own.
            app.Use(async (http, next) =>
            {
                if (http.Request.Path == "/custom")
                {
                    http.SetEndpoint(new Endpoint(
                        context => context.Response.WriteAsync("custom"), EndpointMetadataCollection.Empty, "custom endpoint"));
                }

                await next(http);
            });

            app.UseBehaviorLock();
        });

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal("custom", await api.Client.GetStringAsync("/custom"));
        }

        var warning = Assert.Single(api.Logs.Warnings, text => text.Contains(NoRouteWarning));
        Assert.Contains("'custom endpoint'", warning);
        Assert.Empty(api.Logs.Errors);
    }

    [Fact]
    public async Task Off_mode_logs_nothing()
    {
        await using var api = await OrderApi.StartAsync(GuardMode.Off, app =>
        {
            app.UseBehaviorLock();
            app.UseRouting();
        });

        Assert.Equal("hello", await api.Client.GetStringAsync("/hello"));

        Assert.Empty(api.Logs.Errors);
    }

    /// <summary>
    /// A small API whose order of middleware the test sets. The endpoint <c>/touch</c> makes an access that
    /// the profile does not have.
    /// </summary>
    private sealed class OrderApi : IAsyncDisposable
    {
        private readonly string _directory;
        private readonly WebApplication _app;

        private OrderApi(string directory, WebApplication app, CollectingSink violations, CollectingLogs logs)
        {
            _directory = directory;
            _app = app;
            Violations = violations;
            Logs = logs;
            Client = app.GetTestClient();
        }

        public HttpClient Client { get; }

        public CollectingSink Violations { get; }

        public CollectingLogs Logs { get; }

        public static async Task<OrderApi> StartAsync(GuardMode mode, Action<WebApplication> pipeline)
        {
            var directory = Directory.CreateTempSubdirectory("behaviorlock-").FullName;
            var profilePath = Path.Combine(directory, "behavior.lock.json");
            await File.WriteAllTextAsync(profilePath, Profile);

            var violations = new CollectingSink();
            var logs = new CollectingLogs();
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = directory });
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            builder.Logging.AddProvider(logs);
            builder.Services.AddBehaviorLock(options =>
            {
                options.Mode = mode;
                options.ProfilePath = profilePath;
            });
            builder.Services.AddSingleton<IViolationSink>(violations);

            var app = builder.Build();
            pipeline(app);

            app.MapGet("/hello", () => "hello");
            app.MapGet("/touch", (IAccessGuard guard) =>
            {
                guard.Check(ResourceAccess.Http("GET", "https://example.com/"));
                return "touched";
            });
            app.MapGet("/throw", string () => throw new InvalidOperationException("The endpoint failed."));
            app.MapPost("/json", (Payload payload) => payload.Text);
            app.MapGet("/error/{code}", (int code) => $"error {code}");

            await app.StartAsync();
            return new OrderApi(directory, app, violations, logs);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
            Directory.Delete(_directory, recursive: true);
        }
    }

    private sealed record Payload(string Text);
}
