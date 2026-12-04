using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace BehaviorLock;

/// <summary>Finds the endpoints that the profile does not cover.</summary>
public static class EndpointCoverage
{
    // The method in the key of an endpoint that takes every HTTP method, for example "* /x".
    private const string AnyMethod = "*";

    /// <summary>
    /// Returns the keys of all mapped endpoints that are not in the profile.
    /// Use it in a test to fail the build when an endpoint has no recorded profile.
    /// <para>
    /// Some endpoints take every HTTP method, for example one from <c>app.Map</c> or a conventional MVC action
    /// without an attribute like <c>[HttpGet]</c>. The guard gives such an endpoint the key of the method of each
    /// request. So the profile covers it when it has the endpoint with any method. When it does not, the
    /// returned key has <c>*</c> as the method, for example <c>* /x</c>.
    /// </para>
    /// <para>
    /// The guard writes the same endpoints to the log when the app starts in Audit or Enforce mode,
    /// but there it leaves out the endpoints with the mode Off.
    /// </para>
    /// </summary>
    public static IReadOnlyList<string> FindUnprofiled(IServiceProvider services) =>
        FindUnprofiled(
            services.GetRequiredService<EndpointDataSource>().Endpoints,
            services.GetRequiredService<EndpointProfile>(),
            withModeOff: true);

    /// <param name="endpoints">The mapped endpoints.</param>
    /// <param name="profile">The loaded profile.</param>
    /// <param name="withModeOff">
    /// False leaves out the endpoints that have the mode Off of their own. The guard never checks them,
    /// so they need no profile.
    /// </param>
    internal static IReadOnlyList<string> FindUnprofiled(
        IEnumerable<Endpoint> endpoints, EndpointProfile profile, bool withModeOff)
    {
        var unprofiled = new SortedSet<string>(StringComparer.Ordinal);

        // The keys of the profile without their method. They are made only for an endpoint that takes every method.
        HashSet<string>? withoutMethod = null;

        foreach (var endpoint in endpoints.OfType<RouteEndpoint>())
        {
            if (!withModeOff && endpoint.Metadata.GetMetadata<IGuardModeMetadata>()?.Mode == GuardMode.Off)
            {
                continue;
            }

            // An endpoint only for links, like the one that MVC adds for each conventional route, gets no requests.
            if (endpoint.Metadata.GetMetadata<ISuppressMatchingMetadata>()?.SuppressMatching == true)
            {
                continue;
            }

            if (endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods is { Count: > 0 } methods)
            {
                foreach (var method in methods)
                {
                    var key = EndpointKey.Create(method, endpoint);
                    if (!profile.ContainsEndpoint(key))
                    {
                        unprofiled.Add(key);
                    }
                }

                continue;
            }

            // No method or an empty list of methods: the endpoint takes every method. The guard gives it the key
            // of the method of each request, and that method is not known here. So one entry with any method is
            // enough.
            var anyMethod = EndpointKey.Create(AnyMethod, endpoint);
            withoutMethod ??= profile.EndpointKeys.Select(WithoutMethod).ToHashSet(StringComparer.Ordinal);
            if (!withoutMethod.Contains(WithoutMethod(anyMethod)))
            {
                unprofiled.Add(anyMethod);
            }
        }

        return unprofiled.ToList();
    }

    /// <summary>Returns the key without the method and the space after it. A method never has a space.</summary>
    private static string WithoutMethod(string key) => key[(key.IndexOf(' ') + 1)..];

    /// <summary>Joins the keys for a log line. A long list ends with the number of keys that are left out.</summary>
    internal static string Describe(IReadOnlyList<string> endpoints, int limit = 20) =>
        endpoints.Count <= limit
            ? string.Join(", ", endpoints)
            : $"{string.Join(", ", endpoints.Take(limit))} and {endpoints.Count - limit} more";
}
