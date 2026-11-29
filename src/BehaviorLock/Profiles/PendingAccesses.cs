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
/// </summary>
internal sealed class PendingAccesses(
    IOptions<BehaviorLockOptions> options,
    IPendingStore store,
    EndpointProfile profile,
    ILogger<PendingAccesses> logger) : BackgroundService, IViolationSink
{
    /// <summary>The store is updated at most once per interval, and once more when the host stops.</summary>
    private static readonly TimeSpan WriteInterval = TimeSpan.FromSeconds(10);

    // Guards the fields below. A request holds it for a moment only: no work on the store is done inside.
    private readonly Lock _lock = new();

    // One update of the store at a time. The timer and the stop of the host can come together.
    private readonly Lock _storeLock = new();

    // What the store had at the last update, and what this instance has collected since.
    // An access in it is not collected again, and its size is compared with the limit.
    private EndpointProfile _known = new();

    // The accesses that this instance has collected and not stored yet.
    private EndpointProfile _unsaved = new();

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

        lock (_lock)
        {
            if (_known.IsAllowed(violation.Endpoint, violation.Access))
            {
                return;
            }

            if (_known.AccessCount >= options.Value.PendingLimit)
            {
                if (!_limitReported)
                {
                    _limitReported = true;
                    logger.LogWarning(
                        "The BehaviorLock pending file {Location} is full ({Limit} accesses). " +
                        "New accesses are not written. Review the file and remove its entries",
                        Location,
                        options.Value.PendingLimit);
                }

                return;
            }

            _known.Allow(violation.Endpoint, violation.Access);
            _unsaved.Allow(violation.Endpoint, violation.Access);
        }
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
            bool cleanUp;

            lock (_lock)
            {
                if (_unsaved.AccessCount == 0 && !_cleanUp)
                {
                    return;
                }

                // Accesses that come during the update go into a new collection, for the next update.
                unsaved = _unsaved;
                _unsaved = new EndpointProfile();
                cleanUp = _cleanUp;
            }

            EndpointProfile? stored = null;
            try
            {
                // The store can call this more than once. So it changes nothing but its result.
                store.Update(current =>
                {
                    var next = cleanUp ? current.Except(profile) : current.Copy();
                    var removed = next.AccessCount != current.AccessCount;
                    var added = next.Merge(unsaved, options.Value.PendingLimit) > 0;

                    stored = next;
                    return removed || added ? next : null;
                });
            }
            catch (Exception exception)
            {
                // A read-only file system or a store that is down must not stop the app, and it must not
                // lose what was collected. The next interval tries again.
                lock (_lock)
                {
                    _unsaved.Merge(unsaved);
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
        }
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
