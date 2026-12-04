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
        // The full path, so that the message names the file also when the tool ran in another directory.
        var fullPath = Path.GetFullPath(path);

        Dictionary<string, string[]>? endpoints;
        try
        {
            // ReadAllText takes out a byte order mark at the start of the file.
            var text = File.ReadAllText(fullPath);
            if (string.IsNullOrWhiteSpace(text))
            {
                throw new ToolException($"The file '{fullPath}' is not a profile: the file is empty. {Advice}");
            }

            endpoints = JsonSerializer.Deserialize<Dictionary<string, string[]>>(text);
        }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException)
        {
            throw new ToolException($"Cannot read the file '{fullPath}': {problem.Message}");
        }
        catch (JsonException problem)
        {
            // The reader counts lines and positions from 0. People count from 1.
            var place = problem.LineNumber is { } line
                ? $" at line {line + 1}, position {(problem.BytePositionInLine ?? 0) + 1}"
                : "";
            throw new ToolException($"The file '{fullPath}' is not a profile{place}: {WithoutPlace(problem.Message)} {Advice}");
        }

        foreach (var (endpoint, accesses) in endpoints ?? [])
        {
            // A key like "$format" or "$database" describes the file. It is not an endpoint.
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

    private const string Advice =
        """A profile is a JSON object with a list of strings for each key, like { "GET /a": [ "http: GET https://host" ] }. """ +
        "Correct the file, or record the profile again.";

    /// <summary>
    /// Takes the place out of a message of the JSON reader, because the tool gives it, counted from 1.
    /// The result ends with a period.
    /// </summary>
    private static string WithoutPlace(string message)
    {
        var place = message.IndexOf(" LineNumber: ", StringComparison.Ordinal);
        return (place < 0 ? message : message[..place]).TrimEnd('|', ' ', '.') + ".";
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
