using System.Text.Json;

namespace BehaviorLock.Tool;

/// <summary>
/// The addresses that the app may connect to, with the endpoints that use each one. They come from the
/// <c>http:</c> entries of profile files, and from the option <c>--allow</c>.
/// </summary>
internal sealed class EgressAllowlist
{
    private const string HttpKind = "http: ";

    private readonly SortedDictionary<Destination, SortedSet<string>> _destinations = [];

    /// <summary>Sorted by host and port. The endpoints of each address are sorted too, and empty for <c>--allow</c>.</summary>
    public IReadOnlyDictionary<Destination, SortedSet<string>> Destinations => _destinations;

    /// <summary>
    /// Adds the outbound calls of a recorded profile or of an approved file. Both have the same form:
    /// the key of an endpoint or a scope, and the list of its accesses.
    /// </summary>
    public void AddProfile(string path)
    {
        Dictionary<string, string[]>? endpoints;
        try
        {
            endpoints = JsonSerializer.Deserialize<Dictionary<string, string[]>>(File.ReadAllText(path));
        }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException)
        {
            throw new ToolException($"Cannot read the file '{path}': {problem.Message}");
        }
        catch (JsonException problem)
        {
            throw new ToolException($"The file '{path}' is not a profile: {problem.Message}");
        }

        foreach (var (endpoint, accesses) in endpoints ?? [])
        {
            // A key like "$database" describes the recording. It is not an endpoint.
            if (endpoint.StartsWith('$'))
            {
                continue;
            }

            foreach (var access in accesses ?? [])
            {
                if (access is null || !access.StartsWith(HttpKind, StringComparison.Ordinal))
                {
                    continue;
                }

                // The entry is "http: GET https://hooks.example.com".
                var call = access[HttpKind.Length..];
                var space = call.IndexOf(' ');
                var destination = space < 0 ? null : Destination.FromAuthority(call[(space + 1)..]);

                // A call that the tool leaves out would be blocked by the network. So it is an error, not a warning.
                if (destination is null)
                {
                    throw new ToolException(
                        $"Cannot read the entry '{access}' of '{endpoint}' in the file '{path}'. " +
                        "An entry for an outbound call has the form 'http: GET https://host' or 'http: GET https://host:port'.");
                }

                Add(destination).Add(endpoint);
            }
        }
    }

    /// <summary>Adds an address that no profile has, for example the database. The form is <c>host:port</c>.</summary>
    public void Allow(string hostAndPort)
    {
        var destination = Destination.FromHostAndPort(hostAndPort)
            ?? throw new ToolException(
                $"Cannot read the address '{hostAndPort}' of --allow. " +
                "Use the form host:port, for example db.internal:5432 or [2001:db8::1]:6379.");

        Add(destination);
    }

    private SortedSet<string> Add(Destination destination)
    {
        if (!_destinations.TryGetValue(destination, out var endpoints))
        {
            endpoints = new SortedSet<string>(StringComparer.Ordinal);
            _destinations.Add(destination, endpoints);
        }

        return endpoints;
    }
}
