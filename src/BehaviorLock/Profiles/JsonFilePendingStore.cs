using System.Globalization;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace BehaviorLock;

/// <summary>
/// Keeps the pending accesses: the accesses that are not in the profile and wait for a review.
/// All instances of an app can share one store. Register your own store to keep the accesses in another
/// place than a JSON file, for example in a database that every instance can reach.
/// </summary>
public interface IPendingStore
{
    /// <summary>
    /// Where the accesses are stored, for example a full file path. Used in log messages.
    /// Null means that there is no such place. The guard then collects no pending accesses.
    /// </summary>
    string? Location { get; }

    /// <summary>
    /// Loads the stored accesses. Returns an empty profile when none are stored.
    /// The guard calls it once, when the app starts.
    /// </summary>
    EndpointProfile Load();

    /// <summary>
    /// Changes the stored accesses in one step: reads them, gives them to <paramref name="change"/>, and
    /// stores the profile that it returns. Null means that there is nothing to store.
    /// <para>
    /// No other instance of the app may store accesses between the read and the write, or the accesses of
    /// one instance are lost. A store can call <paramref name="change"/> again with the accesses of a new
    /// read, for example when another instance was faster.
    /// </para>
    /// <para>
    /// The guard calls this on a background thread and never on the thread of a request: at most every
    /// 10 seconds, when the host stops, and only when it has something to store. The method can throw.
    /// The guard then logs the error, keeps its accesses and tries again later.
    /// </para>
    /// <para>
    /// Keep <see cref="EndpointProfile.DroppedAccesses"/> with the accesses, and give them to the profile
    /// with <see cref="EndpointProfile.AddDroppedAccesses(string, long)"/> when you read it. They say which
    /// lists are not complete.
    /// </para>
    /// </summary>
    void Update(Func<EndpointProfile, EndpointProfile?> change);
}

/// <summary>
/// Stores the pending accesses as a JSON file in the format of the profile.
/// <para>
/// Several instances of the app can write the same file, for example on a shared volume. Each update holds
/// a lock file next to the pending file, reads the accesses of the other instances, and adds its own.
/// The lock file has the name of the pending file with <c>.lock</c> at the end. It is empty and it stays.
/// </para>
/// </summary>
internal sealed class JsonFilePendingStore(IOptions<BehaviorLockOptions> options, IHostEnvironment environment) : IPendingStore
{
    /// <summary>
    /// The full path of the pending file, with the values in place of the placeholders.
    /// Null when no pending file is written.
    /// </summary>
    public string? Location { get; } =
        options.Value.PendingPath is { } path ? ProfileFile.Resolve(Expand(path), environment) : null;

    /// <summary>
    /// How long an update waits for the lock file while another instance holds it. An instance holds it
    /// for one read and one write of a small file.
    /// </summary>
    internal TimeSpan LockTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Puts the name of the machine in place of <c>{machine}</c> and the id of the process in place of
    /// <c>{pid}</c>. So each instance of an app can have a file of its own in a shared directory.
    /// Upper and lower case are the same. Every other text stays, also other braces.
    /// </summary>
    internal static string Expand(string path) => path
        .Replace("{machine}", Environment.MachineName, StringComparison.OrdinalIgnoreCase)
        .Replace("{pid}", Environment.ProcessId.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase);

    /// <summary>Reads the file without the lock. A reader never sees a half-written file; see <see cref="Update"/>.</summary>
    public EndpointProfile Load() =>
        Location is null ? new EndpointProfile() : ProfileFile.Read(Location, ProfileFileKind.Pending) ?? new EndpointProfile();

    public void Update(Func<EndpointProfile, EndpointProfile?> change)
    {
        ArgumentNullException.ThrowIfNull(change);

        if (Location is not null)
        {
            ProfileFile.Update(Location, ProfileFileKind.Pending, LockTimeout, change);
        }
    }
}
