using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BehaviorLock;

/// <summary>
/// Collects the accesses that are not in the profile and gives them to the pending store.
/// A person reviews that store. A pending access is either a legal path that the tests do not cover,
/// or an attack. Does nothing when the store has no <see cref="IPendingStore.Location"/>.
/// <para>
/// Several instances of the app can share one store. So this class never writes all that it knows: it adds
/// only its new accesses to what the store has in that moment. An entry that a person or another instance
/// took out of the store is then not put back.
/// </para>
/// <para>
/// Each attack attempt can give a new access. So the store keeps at most
/// <see cref="BehaviorLockOptions.PendingLimit"/> accesses, and at most
/// <see cref="BehaviorLockOptions.PendingLimitPerEndpoint"/> of one endpoint. An attack on one endpoint then
/// cannot push out the gaps of the other endpoints. An access over a limit is not kept, only counted per
/// endpoint in <see cref="EndpointProfile.DroppedAccesses"/>. No entry ever pushes out another one, so an
/// attacker cannot remove the entries that are there.
/// </para>
/// </summary>
internal sealed class PendingAccesses(
    IOptions<BehaviorLockOptions> options,
    IPendingStore store,
    EndpointProfile profile,
    ILogger<PendingAccesses> logger,
    IMeterFactory? meters = null) : BackgroundService, IViolationSink
{
    /// <summary>The store is updated at most once per interval, and once more when the host stops.</summary>
    private static readonly TimeSpan WriteInterval = TimeSpan.FromSeconds(10);

    private readonly int _limit = options.Value.PendingLimit;
    private readonly int _limitPerEndpoint = options.Value.PendingLimitPerEndpointOrDefault;

    // The factory owns the meter and disposes it with the services of the app. Without a store, nothing is dropped.
    private readonly Counter<long>? _droppedCounter = store.Location is null ? null : meters?.Create(ViolationMetrics.MeterName).CreateCounter<long>(
        ViolationMetrics.DroppedCounterName,
        unit: "{access}",
        description: "Accesses that are not in the profile and that the pending store did not keep, because of a limit.");

    // Guards the fields below. A request holds it for a moment only: no work on the store is done inside.
    private readonly Lock _lock = new();

    // One update of the store at a time. The timer and the stop of the host can come together.
    private readonly Lock _storeLock = new();

    // What the store had at the last update, and what this instance has collected since.
    // An access in it is not collected again, and its size is compared with the limits.
    private EndpointProfile _known = new();

    // The accesses that this instance has collected and not stored yet.
    private EndpointProfile _unsaved = new();

    // Per endpoint, the accesses that this instance did not collect because of a limit, since the last update.
    // At most _limit endpoints: an endpoint key can have a method that the client chose.
    private Dictionary<string, long> _dropped = new(StringComparer.Ordinal);

    // The endpoints whose limit was logged. Each is logged once. At most _limit endpoints, as above.
    private readonly HashSet<string> _fullEndpoints = new(StringComparer.Ordinal);

    // True when the store has entries that the profile allows now. The next update takes them out.
    private bool _cleanUp;
    private bool _limitReported;
    private bool _failureReported;

    /// <summary>Where the pending accesses are stored. Null when they are not collected.</summary>
    public string? Location { get; } = store.Location;

    public void Report(GuardViolation violation)
    {
        if (Location is null)
        {
            return;
        }

        var endpoint = violation.Endpoint;
        var access = violation.Access;
        bool endpointFull;

        lock (_lock)
        {
            if (_known.IsAllowed(endpoint, access))
            {
                return;
            }

            // A higher number for a limit that is known already takes no new place. So it is always kept.
            if (access.UpTo is not null && _known.LimitOf(endpoint, access) is not null)
            {
                _known.Allow(endpoint, access);
                _unsaved.Allow(endpoint, access);
                return;
            }

            // The check of the endpoint is the cheap one. It comes first, because an attack hits it most.
            // The whole store is counted only as long as its warning was not logged.
            endpointFull = _known.AccessCountOf(endpoint) >= _limitPerEndpoint;
            var storeFull = (!endpointFull || !_limitReported) && _known.AccessCount >= _limit;

            if (!endpointFull && !storeFull)
            {
                _known.Allow(endpoint, access);
                _unsaved.Allow(endpoint, access);
                return;
            }

            if (_dropped.TryGetValue(endpoint, out var count) || _dropped.Count < _limit)
            {
                _dropped[endpoint] = count + 1;
            }

            if (endpointFull && _fullEndpoints.Count < _limit && _fullEndpoints.Add(endpoint))
            {
                logger.LogWarning(
                    "The endpoint '{Endpoint}' has reached its limit of {Limit} accesses in the BehaviorLock pending file {Location}. " +
                    "New accesses of this endpoint are not written, only counted in $dropped. " +
                    "Many new accesses of one endpoint are often an attack. Review the file and remove its entries",
                    endpoint,
                    _limitPerEndpoint,
                    Location);
            }

            if (storeFull && !_limitReported)
            {
                _limitReported = true;
                logger.LogWarning(
                    "The BehaviorLock pending file {Location} is full ({Limit} accesses). " +
                    "New accesses are not written. Review the file and remove its entries",
                    Location,
                    _limit);
            }
        }

        CountDropped(endpoint, endpointFull, 1);
    }

    /// <summary>Updates the store now, if this instance has something new for it.</summary>
    public void Write()
    {
        if (Location is null)
        {
            return;
        }

        lock (_storeLock)
        {
            EndpointProfile unsaved;
            Dictionary<string, long> dropped;
            bool cleanUp;

            lock (_lock)
            {
                if (_unsaved.AccessCount == 0 && _dropped.Count == 0 && !_cleanUp)
                {
                    return;
                }

                // Accesses that come during the update go into a new collection, for the next update.
                unsaved = _unsaved;
                _unsaved = new EndpointProfile();
                dropped = _dropped;
                _dropped = new Dictionary<string, long>(StringComparer.Ordinal);
                cleanUp = _cleanUp;
            }

            EndpointProfile? stored = null;
            Dictionary<(string Endpoint, bool EndpointFull), long>? leftOut = null;
            try
            {
                // The store can call this more than once. So it changes nothing but its result.
                store.Update(current =>
                {
                    var next = cleanUp ? current.Except(profile) : current.Copy();
                    var removed = next.AccessCount != current.AccessCount;

                    // The limits also hold for the accesses of all instances together. Another instance can
                    // have filled the store or an endpoint since the last update. What does not fit is counted.
                    var notKept = new Dictionary<(string Endpoint, bool EndpointFull), long>();
                    var added = next.Merge(
                        unsaved,
                        _limit,
                        _limitPerEndpoint,
                        (endpoint, endpointFull) => CollectionsMarshal.GetValueRefOrAddDefault(
                            notKept, (endpoint, endpointFull), out _)++) > 0;

                    // The numbers of all instances are added: each counts other requests.
                    var counts = new Dictionary<string, long>(dropped, StringComparer.Ordinal);
                    foreach (var ((endpoint, _), count) in notKept)
                    {
                        CollectionsMarshal.GetValueRefOrAddDefault(counts, endpoint, out _) += count;
                    }

                    var counted = next.AddDroppedAccesses(counts, _limit);

                    stored = next;
                    leftOut = notKept;
                    return removed || added || counted ? next : null;
                });
            }
            catch (Exception exception)
            {
                // A read-only file system or a store that is down must not stop the app, and it must not
                // lose what was collected. The next interval tries again.
                lock (_lock)
                {
                    _unsaved.Merge(unsaved);
                    foreach (var (endpoint, count) in dropped)
                    {
                        CollectionsMarshal.GetValueRefOrAddDefault(_dropped, endpoint, out _) += count;
                    }
                }

                if (!_failureReported)
                {
                    _failureReported = true;
                    logger.LogError(
                        exception,
                        "BehaviorLock cannot write the pending file {Location}. It keeps the accesses and tries again",
                        Location);
                }

                return;
            }

            _failureReported = false;

            lock (_lock)
            {
                _cleanUp = false;

                // The store has the accesses of all instances now. A store that is full has dropped a part
                // of the new ones, and with this they also stop to count as known here.
                // The copy is for a store that keeps the profile it was given.
                if (stored is not null)
                {
                    var known = stored.Copy();
                    known.Merge(_unsaved);
                    _known = known;
                }
            }

            if (leftOut is not null)
            {
                foreach (var ((endpoint, endpointFull), count) in leftOut)
                {
                    CountDropped(endpoint, endpointFull, count);
                }
            }
        }
    }

    /// <summary>Adds accesses that were not kept to the counter, when something listens to it.</summary>
    private void CountDropped(string endpoint, bool endpointFull, long count)
    {
        if (_droppedCounter is not { Enabled: true } counter)
        {
            return;
        }

        counter.Add(count, new TagList
        {
            { ViolationMetrics.EndpointTag, endpoint },
            { ViolationMetrics.LimitTag, endpointFull ? nameof(BehaviorLockOptions.PendingLimitPerEndpoint) : nameof(BehaviorLockOptions.PendingLimit) },
        });
    }

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        if (Location is not null)
        {
            logger.LogInformation("BehaviorLock writes accesses that are not in the profile to {Location}", Location);
            ReadEarlierEntries();
        }

        return base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        Write();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (Location is null)
        {
            return;
        }

        using var timer = new PeriodicTimer(WriteInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                Write();
            }
        }
        catch (OperationCanceledException)
        {
            // The host stops. StopAsync updates the store one more time.
        }
    }

    /// <summary>
    /// Reads the entries of an earlier run and of the other instances, so that they are not collected again.
    /// Entries that the profile allows now must leave the store: somebody approved them or added a test.
    /// This only reads. The first update takes them out.
    /// </summary>
    private void ReadEarlierEntries()
    {
        EndpointProfile earlier;
        try
        {
            earlier = store.Load();
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception,
                "BehaviorLock cannot read the pending file {Location}. It cannot see which accesses are in it already",
                Location);
            return;
        }

        var rest = earlier.Except(profile);

        lock (_lock)
        {
            _cleanUp = rest.AccessCount != earlier.AccessCount;
            rest.Merge(_unsaved);
            _known = rest;
        }
    }
}
