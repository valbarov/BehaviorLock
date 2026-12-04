using System.Globalization;
using System.Text.RegularExpressions;

namespace BehaviorLock;

/// <summary>
/// The allowed resource accesses per endpoint. Thread-safe.
/// <para>
/// An access must be in the profile word for word. A limit is the exception: the profile keeps the
/// highest number of each limit, and every number up to it is allowed. See <see cref="ResourceAccess.UpTo"/>.
/// </para>
/// </summary>
public sealed partial class EndpointProfile
{
    private readonly Dictionary<string, Entries> _endpoints = new(StringComparer.Ordinal);
    private readonly SortedSet<string> _databases = new(StringComparer.Ordinal);
    private readonly SortedDictionary<string, long> _dropped = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();

    /// <summary>Creates an empty profile.</summary>
    public EndpointProfile()
    {
    }

    /// <summary>Creates a profile from the entries of a profile file.</summary>
    public EndpointProfile(IReadOnlyDictionary<string, string[]> endpoints)
    {
        foreach (var (endpoint, accesses) in endpoints)
        {
            var entries = GetOrAdd(endpoint);
            foreach (var access in accesses)
            {
                entries.Add(access);
            }
        }
    }

    /// <summary>
    /// The format of the profile file that this profile was read from; see <see cref="ProfileFile.CurrentFormat"/>.
    /// Null when it is not known: for a store of your own, for a missing file, and for a file without endpoints.
    /// The guard compares it with the format of this version when the app starts.
    /// </summary>
    internal int? Format { get; init; }

    /// <summary>
    /// The databases that the profile was recorded with, for example
    /// <c>Microsoft.EntityFrameworkCore.Sqlite 11.0.0</c>. Empty when the recording made no SQL access.
    /// A profile store must keep them with the profile, because the guard compares them with the database
    /// of the app at startup.
    /// </summary>
    public IReadOnlyCollection<string> Databases
    {
        get
        {
            lock (_lock)
            {
                return _databases.ToArray();
            }
        }
    }

    /// <summary>Adds a database to <see cref="Databases"/>. A profile store calls it when it loads a profile.</summary>
    public void AddDatabase(string database)
    {
        lock (_lock)
        {
            _databases.Add(database);
        }
    }

    /// <summary>
    /// Only for pending accesses: the number of accesses per endpoint that were not stored, because the
    /// endpoint or the whole store had as many accesses as the options allow. The same access counts each
    /// time it comes. A number here means that the list of the endpoint is not complete, and often that
    /// the endpoint was attacked. A pending store of your own must keep these numbers with the accesses.
    /// </summary>
    public IReadOnlyDictionary<string, long> DroppedAccesses
    {
        get
        {
            lock (_lock)
            {
                return new SortedDictionary<string, long>(_dropped, StringComparer.Ordinal);
            }
        }
    }

    /// <summary>
    /// Adds to the number of accesses of an endpoint that were not stored; see <see cref="DroppedAccesses"/>.
    /// A pending store calls it when it loads the accesses.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The count is negative.</exception>
    public void AddDroppedAccesses(string endpoint, long count)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentOutOfRangeException.ThrowIfNegative(count);

        lock (_lock)
        {
            AddDropped(endpoint, count);
        }
    }

    /// <summary>
    /// Adds the numbers of accesses that were not stored. A new endpoint is added only while fewer than
    /// <paramref name="maxEndpoints"/> endpoints have a number. Returns true when a number changed.
    /// </summary>
    internal bool AddDroppedAccesses(IReadOnlyDictionary<string, long> counts, int maxEndpoints)
    {
        lock (_lock)
        {
            var changed = false;
            foreach (var (endpoint, count) in counts)
            {
                if (count > 0 && (_dropped.ContainsKey(endpoint) || _dropped.Count < maxEndpoints))
                {
                    changed |= AddDropped(endpoint, count);
                }
            }

            return changed;
        }
    }

    /// <summary>Registers an endpoint, also when it touches no resources.</summary>
    internal void AddEndpoint(string endpoint)
    {
        lock (_lock)
        {
            GetOrAdd(endpoint);
        }
    }

    /// <summary>Adds an access. A limit is raised to the number of the access when that number is higher.</summary>
    public void Allow(string endpoint, ResourceAccess access)
    {
        lock (_lock)
        {
            var entries = GetOrAdd(endpoint);
            if (access.UpTo is { } number)
            {
                entries.Raise((access.Kind, access.Key), number);
            }
            else
            {
                entries.Accesses.Add(access.ToString());
            }
        }
    }

    /// <summary>
    /// True when the access is in the profile. For a limit: true when the profile has this limit and the
    /// number of the access is not higher.
    /// </summary>
    public bool IsAllowed(string endpoint, ResourceAccess access)
    {
        lock (_lock)
        {
            if (!_endpoints.TryGetValue(endpoint, out var entries))
            {
                return false;
            }

            return access.UpTo is { } number
                ? entries.Limits.TryGetValue((access.Kind, access.Key), out var limit) && number <= limit
                : entries.Accesses.Contains(access.ToString());
        }
    }

    /// <summary>Returns the highest allowed number of this limit, or null when the profile does not have the limit.</summary>
    internal long? LimitOf(string endpoint, ResourceAccess limit)
    {
        lock (_lock)
        {
            return _endpoints.TryGetValue(endpoint, out var entries)
                && entries.Limits.TryGetValue((limit.Kind, limit.Key), out var number) ? number : null;
        }
    }

    /// <summary>
    /// True when the profile has an entry that this access can be compared with: for a limit the same limit
    /// with any number, for another access any access of the same kind.
    /// See <see cref="ResourceAccess.OnlyCheckedWhenRecorded"/>.
    /// </summary>
    internal bool HasEntryLike(string endpoint, ResourceAccess access)
    {
        lock (_lock)
        {
            if (!_endpoints.TryGetValue(endpoint, out var entries))
            {
                return false;
            }

            if (access.UpTo is not null)
            {
                return entries.Limits.ContainsKey((access.Kind, access.Key));
            }

            var prefix = access.Kind + ": ";
            foreach (var known in entries.Accesses)
            {
                if (known.StartsWith(prefix, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>The number of endpoints in the profile. Zero means that nothing was recorded or loaded.</summary>
    public int EndpointCount
    {
        get
        {
            lock (_lock)
            {
                return _endpoints.Count;
            }
        }
    }

    /// <summary>The number of accesses of all endpoints together. A limit counts as one access.</summary>
    public int AccessCount
    {
        get
        {
            lock (_lock)
            {
                return _endpoints.Values.Sum(entries => entries.Count);
            }
        }
    }

    /// <summary>The number of accesses of one endpoint. A limit counts as one access.</summary>
    internal int AccessCountOf(string endpoint)
    {
        lock (_lock)
        {
            return _endpoints.TryGetValue(endpoint, out var entries) ? entries.Count : 0;
        }
    }

    /// <summary>
    /// Adds all endpoints and accesses of the other profile. Of two limits for the same thing, the higher one stays.
    /// Returns the number of accesses that are new or higher. <see cref="DroppedAccesses"/> are not added.
    /// <para>
    /// With <paramref name="atMost"/>, a new access is left out when this profile has that many accesses.
    /// With <paramref name="atMostPerEndpoint"/>, a new access is left out when its endpoint has that many.
    /// A higher number for a limit that is already here takes no new place, so it is always added.
    /// <paramref name="leftOut"/> gets each access that is left out: its endpoint, and true when the endpoint
    /// was full, or false when the whole profile was full. The accesses are added in the sorted order of the
    /// other profile, so the result does not depend on the order in which they were collected.
    /// </para>
    /// </summary>
    internal int Merge(
        EndpointProfile other,
        int atMost = int.MaxValue,
        int atMostPerEndpoint = int.MaxValue,
        Action<string, bool>? leftOut = null)
    {
        var source = other.ToDictionary();

        lock (_lock)
        {
            var count = _endpoints.Values.Sum(entries => entries.Count);
            var added = 0;

            foreach (var (endpoint, accesses) in source)
            {
                _endpoints.TryGetValue(endpoint, out var target);

                // An endpoint without accesses takes no place.
                if (accesses.Length == 0 && target is null && count < atMost)
                {
                    GetOrAdd(endpoint);
                }

                foreach (var access in accesses)
                {
                    // The endpoint is added only with its first access. So an endpoint whose accesses are all
                    // left out does not appear as an empty entry.
                    if (target is null || target.TakesPlace(access))
                    {
                        var endpointFull = (target?.Count ?? 0) >= atMostPerEndpoint;
                        if (endpointFull || count >= atMost)
                        {
                            leftOut?.Invoke(endpoint, endpointFull);
                            continue;
                        }
                    }

                    target ??= GetOrAdd(endpoint);

                    // A higher limit takes the place of the lower one, so it changes the profile but not the count.
                    var before = target.Count;
                    if (target.Add(access))
                    {
                        added++;
                        count += target.Count - before;
                    }
                }
            }

            return added;
        }
    }

    /// <summary>
    /// Returns a new profile with the endpoints, accesses and <see cref="DroppedAccesses"/> of this one,
    /// without <see cref="Databases"/>.
    /// </summary>
    internal EndpointProfile Copy()
    {
        var copy = new EndpointProfile(ToDictionary());
        copy.AddDroppedAccesses(DroppedAccesses, int.MaxValue);
        return copy;
    }

    /// <summary>
    /// Returns a new profile with the accesses of this profile that the other profile does not allow.
    /// <see cref="DroppedAccesses"/> stay: only a person decides that the list of an endpoint is complete.
    /// </summary>
    internal EndpointProfile Except(EndpointProfile other)
    {
        var rest = new Dictionary<string, string[]>(StringComparer.Ordinal);

        foreach (var (endpoint, accesses) in ToDictionary())
        {
            var left = accesses.Where(access => !other.Allows(endpoint, access)).ToArray();
            if (left.Length > 0)
            {
                rest[endpoint] = left;
            }
        }

        var result = new EndpointProfile(rest);
        result.AddDroppedAccesses(DroppedAccesses, int.MaxValue);
        return result;
    }

    /// <summary>True when the profile has this endpoint, also when the endpoint has no accesses.</summary>
    public bool ContainsEndpoint(string endpoint)
    {
        lock (_lock)
        {
            return _endpoints.ContainsKey(endpoint);
        }
    }

    /// <summary>The keys of all endpoints in the profile, as a copy.</summary>
    internal IReadOnlyList<string> EndpointKeys
    {
        get
        {
            lock (_lock)
            {
                return _endpoints.Keys.ToArray();
            }
        }
    }

    /// <summary>The endpoints and their accesses as a sorted copy, so that the saved file gives stable diffs.</summary>
    public SortedDictionary<string, string[]> ToDictionary()
    {
        lock (_lock)
        {
            var copy = new SortedDictionary<string, string[]>(StringComparer.Ordinal);
            foreach (var (endpoint, entries) in _endpoints)
            {
                var limits = entries.Limits.Select(limit =>
                    new ResourceAccess(limit.Key.Kind, limit.Key.Key) { UpTo = limit.Value }.ToString());

                copy[endpoint] = entries.Accesses.Concat(limits).Order(StringComparer.Ordinal).ToArray();
            }

            return copy;
        }
    }

    /// <summary>True when the profile allows this entry of a profile file.</summary>
    private bool Allows(string endpoint, string entry)
    {
        lock (_lock)
        {
            return _endpoints.TryGetValue(endpoint, out var entries) && entries.Allows(entry);
        }
    }

    private Entries GetOrAdd(string endpoint)
    {
        if (!_endpoints.TryGetValue(endpoint, out var entries))
        {
            _endpoints[endpoint] = entries = new Entries();
        }

        return entries;
    }

    /// <summary>Call it inside the lock. Stops at <see cref="long.MaxValue"/>. Returns true when the number changed.</summary>
    private bool AddDropped(string endpoint, long count)
    {
        _dropped.TryGetValue(endpoint, out var known);
        var sum = count > long.MaxValue - known ? long.MaxValue : known + count;
        if (sum == known)
        {
            return false;
        }

        _dropped[endpoint] = sum;
        return true;
    }

    // "rows: up to 100 from SELECT ..." gives the kind "rows", the number 100 and the key "from SELECT ...".
    // A command that is not normalized can have line breaks, so the key can have them too.
    [GeneratedRegex(@"\A(?<kind>[^:]+): up to (?<number>[0-9]+) (?<key>.+)\z", RegexOptions.Singleline)]
    private static partial Regex LimitEntry();

    /// <summary>The accesses of one endpoint.</summary>
    private sealed class Entries
    {
        /// <summary>The accesses that must match word for word, in the form of the profile file.</summary>
        public HashSet<string> Accesses { get; } = new(StringComparer.Ordinal);

        /// <summary>The highest number of each limit.</summary>
        public Dictionary<(string Kind, string Key), long> Limits { get; } = [];

        /// <summary>The number of accesses. A limit counts as one access.</summary>
        public int Count => Accesses.Count + Limits.Count;

        /// <summary>Adds an entry of a profile file. Returns true when it is new, or a higher limit.</summary>
        public bool Add(string entry) =>
            TryReadLimit(entry, out var limit, out var number) ? Raise(limit, number) : Accesses.Add(entry);

        /// <summary>
        /// True when the entry would raise <see cref="Count"/>: a new access, or a limit that is not here.
        /// A higher number for a limit that is here takes no new place.
        /// </summary>
        public bool TakesPlace(string entry) =>
            TryReadLimit(entry, out var limit, out _) ? !Limits.ContainsKey(limit) : !Accesses.Contains(entry);

        public bool Allows(string entry) =>
            TryReadLimit(entry, out var limit, out var number)
                ? Limits.TryGetValue(limit, out var known) && number <= known
                : Accesses.Contains(entry);

        public bool Raise((string Kind, string Key) limit, long number)
        {
            if (Limits.TryGetValue(limit, out var known) && number <= known)
            {
                return false;
            }

            Limits[limit] = number;
            return true;
        }

        private static bool TryReadLimit(string entry, out (string Kind, string Key) limit, out long number)
        {
            limit = default;
            number = 0;

            // Most entries are not limits, and this test is much cheaper than the full match.
            if (!entry.Contains(": up to ", StringComparison.Ordinal))
            {
                return false;
            }

            var match = LimitEntry().Match(entry);
            if (!match.Success
                || !long.TryParse(match.Groups["number"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out number))
            {
                return false;
            }

            limit = (match.Groups["kind"].Value, match.Groups["key"].Value);
            return true;
        }
    }
}
