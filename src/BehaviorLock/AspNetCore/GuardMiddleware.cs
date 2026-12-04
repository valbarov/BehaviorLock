using System.Collections.Concurrent;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BehaviorLock;

/// <summary>
/// Opens a <see cref="GuardContext"/> for each routed request and turns a blocked access into a 403 response.
/// The mode of the request comes from the global mode and the <see cref="IGuardModeMetadata"/> of the endpoint.
/// A change of the global mode applies to the next access, also in a request that is already running.
/// It also checks the caller before the endpoint runs, and the size of the response body.
/// Must run after routing, and after authentication and authorization.
/// When routing runs after it, it logs an error once. An endpoint without a route gets a warning once.
/// </summary>
internal sealed class GuardMiddleware(
    RequestDelegate next,
    IGuardContextAccessor contextAccessor,
    EndpointProfile profile,
    IAccessGuard guard,
    LiveSettings settings,
    IOptions<BehaviorLockOptions> options,
    ILogger<GuardMiddleware> logger)
{
    // The number does not matter here: it only names the limit to look up.
    private static readonly ResourceAccess ResponseSizeLimit = ResourceAccess.ResponseSize(0);

    // Routing gives these endpoints to a request that no endpoint takes, for example one with a wrong
    // HTTP method. They only set the status code, so they need no guard and no warning.
    private static readonly HashSet<string> RejectionEndpoints =
    [
        "405 HTTP Method Not Supported",
        "406 HTTP Unsupported Encoding",
        "415 HTTP Unsupported Media Type",
    ];

    // The number of endpoints without a route that get a warning. It keeps the memory small.
    private const int MaxWarnedEndpoints = 100;

    // The endpoints without a route that already have a warning. One instance of the middleware serves one app.
    private readonly ConcurrentDictionary<string, bool> _warnedEndpoints = new(StringComparer.Ordinal);
    private int _warnedCount;

    // 1 when the error about the order of the middleware is in the log.
    private int _orderLogged;

    public async Task InvokeAsync(HttpContext http)
    {
        var global = settings.Mode;

        if (global == GuardMode.Off)
        {
            await next(http);
            return;
        }

        var found = http.GetEndpoint();
        if (found is null)
        {
            // Most often no route matched, as with a 404 or a static file. Such a request needs no guard.
            try
            {
                await next(http);
            }
            finally
            {
                // Also when the endpoint threw.
                CheckOrder(http);
            }

            return;
        }

        if (found is not RouteEndpoint routeEndpoint)
        {
            WarnAboutEndpointWithoutRoute(found);
            await next(http);
            return;
        }

        var ownMode = routeEndpoint.Metadata.GetMetadata<IGuardModeMetadata>()?.Mode;
        var mode = GuardModes.Effective(global, ownMode);
        if (mode == GuardMode.Off)
        {
            await next(http);
            return;
        }

        var endpoint = EndpointKey.Create(http.Request.Method, routeEndpoint);
        var context = new GuardContext(endpoint, ownMode) { RequestId = http.TraceIdentifier };
        contextAccessor.Current = context;

        if (mode == GuardMode.Learn)
        {
            profile.AddEndpoint(endpoint);
        }

        var serverBody = http.Features.GetRequiredFeature<IHttpResponseBodyFeature>();
        var body = CountResponseBody(http, context, mode, serverBody);

        try
        {
            // A caller that the profile does not know is stopped here, before the endpoint runs.
            if (options.Value.CheckCallers)
            {
                guard.Check(ResourceAccess.Caller(http.User, options.Value.CallerClaims));
            }

            await next(http);

            if (body is not null)
            {
                await body.FinishAsync();
                guard.Check(ResourceAccess.ResponseSize(body.Written));
            }
        }
        catch (Exception) when (context.Violation is not null)
        {
            // The guard blocked an access. The exception may be wrapped by other code.
        }
        finally
        {
            if (body is not null)
            {
                http.Features.Set(serverBody);
            }
        }

        if (context.Violation is null)
        {
            return;
        }

        if (http.Response.HasStarted)
        {
            http.Abort();
        }
        else
        {
            http.Response.Clear();
            http.Response.StatusCode = StatusCodes.Status403Forbidden;
        }
    }

    /// <summary>
    /// Logs an error once when routing chose a route endpoint after the guard had run. That endpoint ran without
    /// a check. Most often the app calls <c>UseRouting</c> after <c>UseBehaviorLock</c>, and then no request
    /// is checked. Middleware after the guard that runs the request again with a new path, like
    /// <c>UseStatusCodePagesWithReExecute</c>, also routes after the guard.
    /// The guard cannot know the endpoint before the request runs, so it can only tell afterwards.
    /// </summary>
    private void CheckOrder(HttpContext http)
    {
        if (Volatile.Read(ref _orderLogged) != 0
            || http.GetEndpoint() is not RouteEndpoint late
            || Interlocked.Exchange(ref _orderLogged, 1) != 0)
        {
            return;
        }

        logger.LogError(
            "BehaviorLock did not check the endpoint '{Endpoint}': routing chose it after the guard had run. " +
            "Most often the app calls UseRouting after UseBehaviorLock. Then the guard checks no request at all, " +
            "also in Enforce mode. Call UseBehaviorLock after UseRouting. Middleware that runs the request again, " +
            "like UseStatusCodePagesWithReExecute, has the same effect for the endpoint that it runs: call such " +
            "middleware before UseBehaviorLock. This error is logged once",
            EndpointKey.Create(http.Request.Method, late));
    }

    /// <summary>
    /// Logs a warning once per endpoint that has no route pattern. Such an endpoint has no key in the profile,
    /// so it is not checked. Other middleware can set it. The endpoints of routing for a request that no
    /// endpoint takes, for example with a wrong HTTP method, are normal and get no warning.
    /// </summary>
    private void WarnAboutEndpointWithoutRoute(Endpoint endpoint)
    {
        var name = endpoint.DisplayName ?? "(no name)";
        if (RejectionEndpoints.Contains(name)
            || _warnedEndpoints.ContainsKey(name)
            || Volatile.Read(ref _warnedCount) >= MaxWarnedEndpoints
            || !_warnedEndpoints.TryAdd(name, true))
        {
            return;
        }

        Interlocked.Increment(ref _warnedCount);
        logger.LogWarning(
            "BehaviorLock does not check the endpoint '{Endpoint}': it has no route pattern, so it has no key " +
            "in the profile. Its requests run without the guard. This warning is logged once for each endpoint",
            name);
    }

    /// <summary>
    /// Puts a counter in front of the response body of the server. Returns null when the size is not needed:
    /// limits are off, or the profile has no size limit for this endpoint and the mode is not Learn.
    /// </summary>
    private GuardedResponseBody? CountResponseBody(
        HttpContext http, GuardContext context, GuardMode mode, IHttpResponseBodyFeature serverBody)
    {
        if (!options.Value.CheckLimits)
        {
            return null;
        }

        var limit = profile.LimitOf(context.Endpoint, ResponseSizeLimit);
        if (limit is null && mode != GuardMode.Learn)
        {
            return null;
        }

        // Only a request that blocks limits stops a write. The others report the size when they have finished.
        var stopsWrites = mode == GuardMode.Enforce && settings.EnforceLimits;
        var body = new GuardedResponseBody(serverBody, guard, context, stopsWrites ? limit : null);
        http.Features.Set<IHttpResponseBodyFeature>(body);
        return body;
    }
}

internal static class EndpointKey
{
    // The route values that name the code behind an endpoint, in the order of the key.
    private static readonly string[] CodeValues = ["area", "controller", "action", "page"];

    /// <summary>Returns for example <c>GET /products/{id}</c>, or null when no route matched.</summary>
    public static string? For(HttpContext http) =>
        http.GetEndpoint() is RouteEndpoint endpoint ? Create(http.Request.Method, endpoint) : null;

    /// <summary>
    /// Returns the method and the route pattern, for example <c>GET /products/{id}</c>.
    /// <para>
    /// A conventional route like <c>{controller=Home}/{action=Index}/{id?}</c> is the pattern of many actions.
    /// So the key also names the values of the action that are route parameters in the pattern, for example
    /// <c>GET {controller=Home}/{action=Index}/{id?} (controller: Home, action: Secret)</c>.
    /// The pattern of an attribute route or a minimal API has no such parameters, so its key has no such part.
    /// </para>
    /// </summary>
    public static string Create(string method, RouteEndpoint endpoint)
    {
        var pattern = endpoint.RoutePattern;
        var key = $"{method.ToUpperInvariant()} {pattern.RawText}";
        if (pattern.RequiredValues.Count == 0)
        {
            return key;
        }

        List<string>? values = null;
        foreach (var name in CodeValues)
        {
            // Only a value that is a route parameter of the pattern is added. When the pattern has no such
            // parameter, as with an attribute route, the pattern itself already belongs to this action only.
            if (pattern.RequiredValues.TryGetValue(name, out var value)
                && value is string { Length: > 0 } text
                && pattern.GetParameter(name) is not null)
            {
                (values ??= []).Add($"{name}: {text}");
            }
        }

        return values is null ? key : $"{key} ({string.Join(", ", values)})";
    }
}
