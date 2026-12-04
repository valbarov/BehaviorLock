using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BehaviorLock.Tests;

/// <summary>
/// A tiny API on a test server with a conventional MVC route. The route is the pattern of several actions.
/// It also has an attribute-routed controller, <see cref="ModeTestController"/>, and two minimal APIs.
/// <c>/any</c> and the action <see cref="HomeController.Any"/> take every HTTP method.
/// Every endpoint makes the same SQL access, so no database is needed. The profile file is in a temporary directory.
/// </summary>
public sealed class ConventionalRouteApi : IAsyncDisposable
{
    public const string Route = "{controller=Home}/{action=Index}/{id?}";

    public static readonly ResourceAccess Products = ResourceAccess.Sql("SELECT * FROM Products");

    private readonly string _directory;
    private readonly WebApplication _app;

    private ConventionalRouteApi(string directory, WebApplication app, CollectingSink violations, CollectingLogs logs)
    {
        _directory = directory;
        _app = app;
        Violations = violations;
        Logs = logs;
        Client = app.GetTestClient();
    }

    public HttpClient Client { get; }

    public CollectingSink Violations { get; }

    /// <summary>The log lines of the guard.</summary>
    public CollectingLogs Logs { get; }

    public EndpointProfile Profile => _app.Services.GetRequiredService<EndpointProfile>();

    public IServiceProvider Services => _app.Services;

    /// <summary>Starts the API with this content of the profile file.</summary>
    public static async Task<ConventionalRouteApi> StartAsync(GuardMode mode, string profile)
    {
        var directory = Directory.CreateTempSubdirectory("behaviorlock-").FullName;
        var profilePath = Path.Combine(directory, "behavior.lock.json");
        await File.WriteAllTextAsync(profilePath, profile);

        var violations = new CollectingSink();
        var logs = new CollectingLogs();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = directory });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(logs);
        ReloadableSettings.Add(builder.Configuration, mode);
        builder.Services.AddBehaviorLock(
            builder.Configuration.GetSection(ReloadableSettings.Section), options => options.ProfilePath = profilePath);
        builder.Services.AddSingleton<IViolationSink>(violations);
        builder.Services.AddControllers().AddApplicationPart(typeof(HomeController).Assembly);

        var app = builder.Build();

        app.UseBehaviorLock();

        app.MapGet("/minimal", Touch);
        app.Map("/any", Touch);
        app.MapControllers();
        app.MapControllerRoute("default", Route);

        try
        {
            await app.StartAsync();
        }
        catch
        {
            await app.DisposeAsync();
            Directory.Delete(directory, recursive: true);
            throw;
        }

        return new ConventionalRouteApi(directory, app, violations, logs);
    }

    /// <summary>Makes the access that every endpoint of this API makes.</summary>
    public static string Touch(IAccessGuard guard)
    {
        guard.Check(Products);
        return "ok";
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
        Directory.Delete(_directory, recursive: true);
    }
}

/// <summary>
/// Has no route attribute, so only the conventional route of <see cref="ConventionalRouteApi"/> reaches it.
/// Other test APIs map only attribute routes, so there it has no endpoint.
/// </summary>
public sealed class HomeController(IAccessGuard guard) : ControllerBase
{
    [HttpGet]
    public string Index() => ConventionalRouteApi.Touch(guard);

    [HttpGet]
    public string Secret() => ConventionalRouteApi.Touch(guard);

    // No attribute like [HttpGet], so the action takes every HTTP method.
    public string Any() => ConventionalRouteApi.Touch(guard);
}

/// <summary>Like <see cref="HomeController"/>, a second controller on the same conventional route.</summary>
public sealed class AdminController(IAccessGuard guard) : ControllerBase
{
    [HttpGet]
    public string Delete() => ConventionalRouteApi.Touch(guard);
}
