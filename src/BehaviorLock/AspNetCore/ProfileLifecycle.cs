using System.Runtime.ExceptionServices;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BehaviorLock;

/// <summary>
/// Logs the guard state on start. Stops the start when Enforce mode has no profile, a profile of a newer
/// format, or a profile that was recorded with another database provider. Warns about a profile of an older
/// format, and logs an error for Learn mode in production.
/// Names the endpoints that the profile does not have, so that the gap is seen before the first 403.
/// Saves the profile on shutdown in Learn mode.
/// <para>
/// It also follows <see cref="BehaviorLockOptions.Mode"/> while the app runs, so that a change of the
/// configuration can turn the blocking off without a new deploy. Only Off, Audit and Enforce can change
/// into each other. A change that would have stopped the start is refused, and the mode stays as it is.
/// </para>
/// <para>
/// It follows <see cref="BehaviorLockOptions.EnforceLimits"/> in the same way. Every value of it is legal,
/// so that change is never refused, also when the mode of the same reload is.
/// </para>
/// </summary>
internal sealed class ProfileLifecycle(
    EndpointProfile profile,
    IProfileStore store,
    IEnumerable<EndpointDataSource> endpointSources,
    DatabaseCheck databaseCheck,
    IServiceScopeFactory scopes,
    LiveSettings settings,
    IOptionsMonitor<BehaviorLockOptions> options,
    IHostEnvironment environment,
    ILogger<ProfileLifecycle> logger) : IHostedLifecycleService
{
    private readonly Lock _saveLock = new();
    private bool _saved;
    private ExceptionDispatchInfo? _saveFailure;

    // Guards the fields below. A change of the options comes on a thread of the configuration.
    private readonly Lock _changeLock = new();
    private IDisposable? _changes;
    private bool _started;

    // The options of the last change that came before the app had started.
    private BehaviorLockOptions? _early;

    // The endpoints without a profile are named once: at the start, or when the mode leaves Off.
    private bool _coverageLogged;

    // The mode of the last refused change. One change of a file can come more than once, and is logged once.
    private GuardMode? _refused;

    // Why no endpoint can run in Enforce mode with this profile. Null when nothing is wrong, or not known yet.
    private string? _problem;
    private bool _problemKnown;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var mode = settings.Mode;
        CheckLearnInProduction(mode);

        // Off mode does not touch the database. The check is made when the mode changes.
        var problem = mode == GuardMode.Off ? null : Problem(mode);

        if (problem is not null && mode == GuardMode.Enforce)
        {
            throw new InvalidOperationException($"BehaviorLock mode is Enforce, but {problem}");
        }

        WarnAboutEmptyProfile(mode);
        WarnAboutFormat(mode);

        logger.LogInformation(
            "BehaviorLock mode is {Mode}; the profile at {Location} has {Count} endpoints",
            mode,
            store.Location,
            profile.EndpointCount);

        // Only the options without a name are used. A change is applied when the app has started.
        _changes = options.OnChange((changed, name) =>
        {
            if (string.IsNullOrEmpty(name))
            {
                OnOptionsChanged(changed);
            }
        });
        return Task.CompletedTask;
    }

    /// <summary>
    /// Checks the endpoints that have their own mode. The endpoints are known only now,
    /// after the server has built the request pipeline.
    /// </summary>
    public Task StartedAsync(CancellationToken cancellationToken)
    {
        if (settings.Mode == GuardMode.Audit && _problem is not null && FindEnforcedEndpoint() is { } endpoint)
        {
            throw new InvalidOperationException($"BehaviorLock endpoint '{endpoint}' has the mode Enforce, but {_problem}");
        }

        lock (_changeLock)
        {
            _started = true;
            WarnAboutUnprofiledEndpoints(settings.Mode);
            if (_early is { } changed)
            {
                Apply(changed);
            }
        }

        return Task.CompletedTask;
    }

    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _changes?.Dispose();

        if (settings.Mode == GuardMode.Learn)
        {
            // A host can run StopAsync twice in parallel (WebApplicationFactory does). Save once,
            // and let the second call wait, so that the file is complete when any of the calls returns.
            // The file store adds the recording to what the file has now, so other hosts that record at the
            // same time lose nothing. When the save fails, the exception names the file and the host stop fails.
            // The second call then fails with the same exception. It must not try again: the caller of the first
            // call already has the exception, and does not expect that the host still writes files.
            lock (_saveLock)
            {
                _saveFailure?.Throw();

                if (!_saved)
                {
                    try
                    {
                        store.Save(profile);
                    }
                    catch (Exception exception)
                    {
                        _saveFailure = ExceptionDispatchInfo.Capture(exception);
                        throw;
                    }

                    _saved = true;
                    logger.LogInformation("BehaviorLock saved the profile to {Location}", store.Location);
                }
            }
        }

        return Task.CompletedTask;
    }

    private void OnOptionsChanged(BehaviorLockOptions changed)
    {
        lock (_changeLock)
        {
            // The endpoints are not known before the start has ended. StartedAsync applies the last change.
            if (!_started)
            {
                _early = changed;
                return;
            }

            Apply(changed);
        }
    }

    /// <summary>
    /// Takes over the settings that can change while the app runs. It runs inside the reload of the
    /// configuration, so no exception may leave it.
    /// </summary>
    private void Apply(BehaviorLockOptions changed)
    {
        try
        {
            // The limits come first: they need no check, so a refused mode does not hold them back.
            ApplyEnforceLimits(changed.EnforceLimits);
            ApplyMode(changed.Mode);
        }
        catch (Exception exception)
        {
            logger.LogError(
                exception,
                "BehaviorLock failed in a change of its configuration. The mode is now {Mode} and EnforceLimits is {EnforceLimits}",
                settings.Mode,
                settings.EnforceLimits);
        }
    }

    private void ApplyEnforceLimits(bool wanted)
    {
        var current = settings.EnforceLimits;
        if (wanted == current)
        {
            return;
        }

        settings.ChangeEnforceLimits(wanted);

        // Like a change of the mode, this changes what the guard blocks. So it is a warning too.
        logger.LogWarning("BehaviorLock EnforceLimits changed from {Old} to {New}", current, wanted);
    }

    /// <summary>Changes the global mode, or logs why not.</summary>
    private void ApplyMode(GuardMode wanted)
    {
        var current = settings.Mode;
        if (wanted == current)
        {
            _refused = null;
            return;
        }

        if (WhyNot(current, wanted) is { } reason)
        {
            if (_refused != wanted)
            {
                _refused = wanted;
                logger.LogError(
                    "BehaviorLock stays in the mode {Mode}. The change to {Wanted} was refused: {Reason}",
                    current,
                    wanted,
                    reason);
            }

            return;
        }

        _refused = null;
        settings.ChangeMode(wanted);

        // A change of the mode changes what an attacker can do, so it must be easy to find in the log.
        logger.LogWarning("BehaviorLock mode changed from {Old} to {New}", current, wanted);
        WarnAboutEmptyProfile(wanted);
        WarnAboutUnprofiledEndpoints(wanted);
    }

    /// <summary>Returns why the mode cannot change, or null when it can.</summary>
    private string? WhyNot(GuardMode current, GuardMode wanted)
    {
        if (current == GuardMode.Learn)
        {
            return "Learn mode records the profile until the app stops. Start the app again with the new mode.";
        }

        // Learn in a running app would allow every access without a report, and it would save the approved
        // accesses into the recorded profile.
        if (wanted is not (GuardMode.Off or GuardMode.Audit or GuardMode.Enforce))
        {
            return "a running app can only change between Off, Audit and Enforce. Start the app again for Learn mode.";
        }

        // The same checks as on start. Off needs none, so the way to Off is always open.
        if (wanted == GuardMode.Off || Problem(wanted) is not { } problem)
        {
            return null;
        }

        if (wanted == GuardMode.Enforce)
        {
            return problem;
        }

        return FindEnforcedEndpoint() is { } endpoint
            ? $"endpoint '{endpoint}' has the mode Enforce, but {problem}"
            : null;
    }

    /// <summary>
    /// Learn mode allows every access and adds it to the profile. In production that is most often a wrong
    /// configuration, and the requests of an attacker would become legal entries. A running app cannot change
    /// to Learn mode, so a check at the start is enough.
    /// </summary>
    private void CheckLearnInProduction(GuardMode mode)
    {
        if (mode != GuardMode.Learn || !environment.IsProduction())
        {
            return;
        }

        if (!options.CurrentValue.AllowLearnInProduction)
        {
            throw new InvalidOperationException(
                "BehaviorLock mode is Learn, but the environment is Production and AllowLearnInProduction is false. " +
                "Learn mode allows every access. Set Mode to Audit or Enforce, and record the profile in tests.");
        }

        // An error and not a warning: the guard protects nothing now, like when it runs before routing.
        logger.LogError(
            "BehaviorLock mode is Learn in the Production environment. Learn mode allows every access and adds it to " +
            "the profile at {Location}, so the guard protects nothing, and the requests of an attacker become legal " +
            "entries. Set Mode to Audit or Enforce, and record the profile in tests. To stop such a start, set " +
            "AllowLearnInProduction to false",
            store.Location);
    }

    /// <summary>
    /// Warns about a profile of an older format, in every mode. Warns about a profile of a newer format in the
    /// modes that start with it: Enforce mode has stopped the start already.
    /// </summary>
    private void WarnAboutFormat(GuardMode mode)
    {
        if (profile.Format is not { } format || format == ProfileFile.CurrentFormat)
        {
            return;
        }

        if (format < ProfileFile.CurrentFormat)
        {
            logger.LogWarning(
                "BehaviorLock: the profile at {Location} has the format {Format}, and this version writes the format " +
                "{CurrentFormat}. Record the profile again: {Changes} With the old profile, Enforce mode can block legal " +
                "requests. Delete the file before the recording, because Learn mode adds to the entries in the file. " +
                "The changelog of BehaviorLock lists each change",
                store.Location,
                format,
                ProfileFile.CurrentFormat,
                ProfileFile.ChangesOfTheCurrentFormat);
        }
        else if (mode != GuardMode.Enforce)
        {
            logger.LogWarning(
                "BehaviorLock mode is {Mode}, but {Problem} Enforce mode does not start with this profile",
                mode,
                NewerFormat(format));
        }
    }

    private string NewerFormat(int format) =>
        $"the profile at '{store.Location}' has the format {format}, and this version of BehaviorLock knows only the " +
        $"formats up to {ProfileFile.CurrentFormat}. A newer version of BehaviorLock recorded it, and an older version " +
        "cannot check it safely. Update BehaviorLock, or record the profile again with this version.";

    // A wrong database provider is already in the log, as an error of the database check.
    private void WarnAboutEmptyProfile(GuardMode mode)
    {
        if (mode == GuardMode.Audit && _problem is not null && profile.EndpointCount == 0)
        {
            logger.LogWarning("BehaviorLock mode is Audit, but {Problem}", _problem);
        }
    }

    /// <summary>
    /// The endpoints are known only when the server has built the request pipeline, so this runs after
    /// the start. Off and Learn mode check nothing, and an empty profile has a message of its own.
    /// An endpoint with the mode Off is never checked, so it needs no profile.
    /// </summary>
    private void WarnAboutUnprofiledEndpoints(GuardMode mode)
    {
        if (_coverageLogged || mode is not (GuardMode.Audit or GuardMode.Enforce) || profile.EndpointCount == 0)
        {
            return;
        }

        _coverageLogged = true;

        var unprofiled = EndpointCoverage.FindUnprofiled(
            endpointSources.SelectMany(source => source.Endpoints), profile, withModeOff: false);
        if (unprofiled.Count == 0)
        {
            return;
        }

        logger.LogWarning(
            "BehaviorLock: the profile at {Location} does not have {Count} of the endpoints of the app: {Endpoints}. " +
            "Enforce mode blocks every SQL command and every outbound call of such an endpoint. " +
            "Add a legal request for each of them to the recording",
            store.Location,
            unprofiled.Count,
            EndpointCoverage.Describe(unprofiled));
    }

    /// <summary>
    /// Finds the problem once. Outside Learn mode the profile does not change while the app runs,
    /// and the app keeps its database. So a later change of the mode costs nothing here.
    /// </summary>
    private string? Problem(GuardMode mode)
    {
        if (!_problemKnown)
        {
            _problem = FindProblem(mode);
            _problemKnown = true;
        }

        return _problem;
    }

    private string? FindProblem(GuardMode mode)
    {
        // In Learn mode this call records the database. In the other modes it compares it.
        var database = databaseCheck.ObserveRegisteredContexts(scopes);

        if (mode == GuardMode.Learn)
        {
            return null;
        }

        // An empty profile allows nothing. Most often the file is missing or ProfilePath is wrong.
        if (profile.EndpointCount == 0)
        {
            return $"the profile at '{store.Location}' is missing or empty, so it allows no access. " +
                "Record the profile in Learn mode and deploy the file with the app, or correct ProfilePath.";
        }

        if (profile.Format > ProfileFile.CurrentFormat)
        {
            return NewerFormat(profile.Format.Value);
        }

        return database is { Match: DatabaseMatch.OtherProvider }
            ? $"the profile at '{store.Location}' does not fit the database of the app: {databaseCheck.Explain(database)}"
            : null;
    }

    private string? FindEnforcedEndpoint() => endpointSources
        .SelectMany(source => source.Endpoints)
        .FirstOrDefault(endpoint => endpoint.Metadata.GetMetadata<IGuardModeMetadata>()?.Mode == GuardMode.Enforce)
        ?.DisplayName;
}
