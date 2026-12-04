using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace BehaviorLock;

/// <summary>
/// Loads and saves the recorded profile. Register your own store to keep the profile in another place
/// than a JSON file.
/// </summary>
public interface IProfileStore
{
    /// <summary>Where the profile is stored, for example a full file path. Used in log and error messages.</summary>
    string Location { get; }

    /// <summary>Loads the profile. Returns an empty profile when none is stored.</summary>
    EndpointProfile Load();

    /// <summary>
    /// Saves the profile with its <see cref="EndpointProfile.Databases"/>. Learn mode calls it when the host stops.
    /// <para>
    /// Several hosts can record at the same time and save to the same place, for example the test classes of
    /// one test run. Then a store should add the profile to what it has in that moment, and not replace it.
    /// Else the last host that stops wins, and the entries of the other hosts are lost.
    /// </para>
    /// </summary>
    void Save(EndpointProfile profile);
}

/// <summary>
/// Stores the profile as a readable JSON file: endpoint key → sorted list of accesses.
/// <para>
/// Several hosts can save to the same file, also from several processes. A save holds a lock file next to the
/// profile file, reads the file as it is now, and adds the profile to it. Of two limits for the same thing, the
/// higher one stays. So the file is the same as if one host had recorded all of it, and the order in which the
/// hosts stop does not change it. The lock file has the name of the profile file with <c>.lock</c> at the end.
/// </para>
/// </summary>
internal sealed class JsonFileProfileStore(IOptions<BehaviorLockOptions> options, IHostEnvironment environment) : IProfileStore
{
    /// <summary>The full path of the profile file. A relative path is resolved against the content root.</summary>
    public string Location => ProfileFile.Resolve(options.Value.ProfilePath, environment);

    /// <summary>
    /// How long a save waits for the lock file while another host holds it. A host holds it for one read and
    /// one write of the file, but many test hosts can stop in the same moment.
    /// </summary>
    internal TimeSpan LockTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Loads the profile file. A missing file gives an empty profile.</summary>
    /// <exception cref="InvalidDataException">The file is not a profile. The message names the file.</exception>
    public EndpointProfile Load() => ProfileFile.Read(Location, ProfileFileKind.Profile) ?? new EndpointProfile();

    public void Save(EndpointProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var location = Location;

        try
        {
            ProfileFile.Update(location, ProfileFileKind.Profile, LockTimeout, stored =>
            {
                stored.Merge(profile);
                foreach (var database in profile.Databases)
                {
                    stored.AddDatabase(database);
                }

                return stored;
            });
        }
        catch (InvalidDataException exception)
        {
            // The file on disk is not changed, so the entries of the other hosts stay.
            throw new InvalidDataException(
                $"BehaviorLock did not save the recorded profile, and the file '{location}' was not changed. " +
                exception.Message,
                exception);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new IOException(
                $"BehaviorLock did not save the recorded profile to '{location}'. {exception.Message}",
                exception);
        }
    }
}
