using Microsoft.Extensions.Options;

namespace BehaviorLock;

/// <summary>What the guard does with an access that is not in the profile.</summary>
public enum GuardMode
{
    /// <summary>The guard does nothing.</summary>
    Off,

    /// <summary>Every resource access is added to the profile. The profile is saved on shutdown.</summary>
    Learn,

    /// <summary>Accesses outside the profile are reported but allowed.</summary>
    Audit,

    /// <summary>Accesses outside the profile are reported and blocked.</summary>
    Enforce,
}

/// <summary>The options of the guard. Bind them to the configuration section <c>BehaviorLock</c>.</summary>
public sealed class BehaviorLockOptions
{
    /// <summary>
    /// The global mode. The default is <see cref="GuardMode.Audit"/>. One endpoint or route group can have
    /// its own mode; see <see cref="BehaviorLockAttribute"/>.
    /// <para>
    /// A change of this value in the configuration applies while the app runs, between Off, Audit and
    /// Enforce. Only this option and <see cref="EnforceLimits"/> can change so. Every other option is read
    /// once, when the app starts.
    /// </para>
    /// </summary>
    public GuardMode Mode { get; set; } = GuardMode.Audit;

    /// <summary>
    /// False stops the start of the app when <see cref="Mode"/> is <see cref="GuardMode.Learn"/> and the
    /// environment is Production. The default is true: the app starts, and the guard logs an error.
    /// <para>
    /// Learn mode allows every access and adds it to the profile. In production the guard then protects
    /// nothing, and the requests of an attacker become legal entries. Most often a wrong configuration
    /// causes it. Set this option to false in the configuration of production to make such a start fail.
    /// </para>
    /// </summary>
    public bool AllowLearnInProduction { get; set; } = true;

    /// <summary>
    /// Path of the profile file. A relative path is resolved against the content root of the app,
    /// the same directory that holds appsettings.json.
    /// </summary>
    public string ProfilePath { get; set; } = "behavior.lock.json";

    /// <summary>
    /// Path of the pending file, or null to write none. The guard writes every access that is not in the
    /// profile to this file, in the format of the profile. A person reviews the file and moves the legal
    /// accesses to the approved file. A relative path is resolved like <see cref="ProfilePath"/>.
    /// <para>
    /// Several instances of the app can write the same file, for example on a shared volume. Each instance
    /// adds its accesses to the accesses of the others. The file system must support file locks for this.
    /// </para>
    /// <para>
    /// The path can have the placeholders <c>{machine}</c>, for the name of the machine, and <c>{pid}</c>,
    /// for the id of the process. With them each instance writes its own file in one directory. In a container
    /// the name of the machine is the name of the container.
    /// </para>
    /// <para>
    /// The path is for the store of the package. An <see cref="IPendingStore"/> of your own does not use it.
    /// </para>
    /// </summary>
    public string? PendingPath { get; set; }

    /// <summary>
    /// The largest number of accesses in the pending file, of all instances together. Each attack attempt
    /// can give a new access, so the file must not grow without end. Further accesses are still reported,
    /// but not written. They are counted in the file; see <see cref="PendingLimitPerEndpoint"/>.
    /// Must be 1 or more.
    /// </summary>
    public int PendingLimit { get; set; } = 1000;

    /// <summary>
    /// The largest number of accesses of one endpoint in the pending file, of all instances together.
    /// So an attack on one endpoint cannot fill the whole file, and the gaps of the other endpoints are still
    /// written. Null means 50, or <see cref="PendingLimit"/> when that is smaller. A value must be from 1 to
    /// <see cref="PendingLimit"/>.
    /// <para>
    /// With the defaults, at least 20 endpoints fit in the file. The real gaps of one endpoint are most often
    /// a few accesses, one for each legal path that the tests miss.
    /// </para>
    /// <para>
    /// The guard counts the accesses that it does not write, per endpoint, in the key <c>$dropped</c> of the
    /// pending file. It logs a warning once for each endpoint that reaches the limit.
    /// </para>
    /// </summary>
    public int? PendingLimitPerEndpoint { get; set; }

    /// <summary>The default of <see cref="PendingLimitPerEndpoint"/>.</summary>
    internal const int DefaultPendingLimitPerEndpoint = 50;

    /// <summary>The value of <see cref="PendingLimitPerEndpoint"/> that applies, also when it is not set.</summary>
    internal int PendingLimitPerEndpointOrDefault =>
        PendingLimitPerEndpoint ?? Math.Min(DefaultPendingLimitPerEndpoint, PendingLimit);

    /// <summary>
    /// Path of the approved file, or null to use none. It lists accesses that a person reviewed and accepted.
    /// They are allowed like the accesses of the profile. The file has the format of the profile, and the
    /// recording never changes it. A relative path is resolved like <see cref="ProfilePath"/>.
    /// </summary>
    public string? ApprovedPath { get; set; }

    /// <summary>
    /// Records and checks the kind of caller of each endpoint: anonymous, signed in, and the roles.
    /// The check needs the user of the request, so the guard middleware must run after authentication
    /// and authorization. False means that callers are not recorded and not checked.
    /// </summary>
    public bool CheckCallers { get; set; } = true;

    /// <summary>
    /// More claim types that are part of the kind of caller, for example <c>scope</c>. The roles are always
    /// part of it. Each value of such a claim gives one part of the <c>caller:</c> entry, and a value with
    /// spaces counts as a list of values. Use only claims with few values: a claim that differs for each
    /// user, such as the user id, gives one kind of caller per user. A change of this list needs a new recording.
    /// </summary>
    public IList<string> CallerClaims { get; set; } = [];

    /// <summary>
    /// Checks the requests of every <see cref="HttpClient"/> of the process, also of a client that a package
    /// creates by itself, and each redirect hop. False means that only the clients of
    /// <c>IHttpClientFactory</c> are checked, and only their first address.
    /// <para>
    /// The check needs an activity for each request. So a request without an activity around it, for example
    /// in a background job, gets a <c>traceparent</c> header that it did not have before.
    /// </para>
    /// </summary>
    public bool CheckAllHttpClients { get; set; } = true;

    /// <summary>
    /// Records and checks the limits of each endpoint: the rows that a SQL command returns, the rows that a
    /// SQL command changes, and the size of the response body. False means that limits are not recorded and
    /// not checked.
    /// </summary>
    public bool CheckLimits { get; set; } = true;

    /// <summary>
    /// False means that a number over a limit is reported, but never blocked, also in Enforce mode.
    /// Every other access is still blocked. Use it while the limits still come from small test data:
    /// the pending file then shows the numbers that production needs.
    /// <para>
    /// A change of this value in the configuration applies while the app runs.
    /// </para>
    /// </summary>
    public bool EnforceLimits { get; set; } = true;

    /// <summary>
    /// The largest number of SQL command texts whose shapes the guard keeps, so that it normalizes each
    /// text once. When the cache is full, it starts again from empty. Zero turns the cache off, and
    /// every command is normalized again.
    /// </summary>
    public int SqlShapeCacheSize { get; set; } = 1000;
}

/// <summary>Stops the start of the app when the limits of the pending file make no sense.</summary>
internal sealed class BehaviorLockOptionsValidator : IValidateOptions<BehaviorLockOptions>
{
    public ValidateOptionsResult Validate(string? name, BehaviorLockOptions options)
    {
        var failures = new List<string>();

        if (options.PendingLimit < 1)
        {
            failures.Add($"BehaviorLock: PendingLimit must be 1 or more, but it is {options.PendingLimit}.");
        }

        if (options.PendingLimitPerEndpoint is { } perEndpoint
            && (perEndpoint < 1 || perEndpoint > options.PendingLimit))
        {
            failures.Add(
                $"BehaviorLock: PendingLimitPerEndpoint must be from 1 to PendingLimit ({options.PendingLimit}), " +
                $"but it is {perEndpoint}.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
