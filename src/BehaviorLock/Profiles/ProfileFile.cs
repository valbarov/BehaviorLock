using System.Diagnostics;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Hosting;

namespace BehaviorLock;

/// <summary>
/// Reads and writes the JSON form of a profile: endpoint key → sorted list of accesses.
/// The recorded profile, the approved file and the pending file all use this form.
/// The recorded profile also has the key <c>$database</c> with the databases it was recorded with.
/// The pending file can have the key <c>$dropped</c> with the accesses that it did not keep; see
/// <see cref="EndpointProfile.DroppedAccesses"/>. A file without these keys is read as before.
/// </summary>
internal static partial class ProfileFile
{
    /// <summary>No endpoint key can be equal to this key, because an endpoint key starts with an HTTP method.</summary>
    private const string DatabaseKey = "$database";

    /// <summary>
    /// The numbers of <see cref="EndpointProfile.DroppedAccesses"/>, one line per endpoint, for example
    /// <c>GET /products: 9950 accesses</c>. A list of strings, so that every file stays a map of string lists.
    /// </summary>
    internal const string DroppedKey = "$dropped";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        // Keeps quotes and angle brackets in SQL readable in the file.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>How often the move over the file is tried while a reader has that file open.</summary>
    private const int ReplaceAttempts = 20;

    // One lock for the process. A host can run StopAsync twice in parallel
    // (WebApplicationFactory does), so two saves of the same file can overlap.
    private static readonly Lock FileLock = new();

    /// <summary>
    /// Returns the full path. A relative path is resolved against the content root, like appsettings.json.
    /// The current directory is not used, because it depends on how the process was started.
    /// </summary>
    public static string Resolve(string path, IHostEnvironment environment) =>
        Path.GetFullPath(path, environment.ContentRootPath);

    /// <summary>Returns null when the file does not exist.</summary>
    public static EndpointProfile? Read(string path)
    {
        lock (FileLock)
        {
            if (!File.Exists(path))
            {
                return null;
            }

            var endpoints = JsonSerializer.Deserialize<Dictionary<string, string[]>>(File.ReadAllText(path), JsonOptions) ?? [];
            endpoints.Remove(DatabaseKey, out var databases);

            // The key is taken out of every file, so that it never counts as an endpoint. This also covers a
            // pending file that a person copies to the approved file.
            endpoints.Remove(DroppedKey, out var dropped);

            var profile = new EndpointProfile(endpoints);
            foreach (var database in databases ?? [])
            {
                profile.AddDatabase(database);
            }

            foreach (string? line in dropped ?? [])
            {
                // A line that a person changed and that has no number is left out.
                if (TryReadDropped(line, out var endpoint, out var count))
                {
                    profile.AddDroppedAccesses(endpoint, count);
                }
            }

            return profile;
        }
    }

    public static void Write(string path, EndpointProfile profile)
    {
        var content = profile.ToDictionary();
        if (profile.Databases.Count > 0)
        {
            content[DatabaseKey] = [.. profile.Databases];
        }

        var dropped = profile.DroppedAccesses;
        if (dropped.Count > 0)
        {
            content[DroppedKey] = dropped.Select(pair => FormatDropped(pair.Key, pair.Value)).ToArray();
        }

        var json = JsonSerializer.Serialize(content, JsonOptions) + Environment.NewLine;

        lock (FileLock)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, json);
        }
    }

    /// <summary>
    /// Changes the file in one step, also when other processes write it: holds a lock file, reads the file as it
    /// is now, gives it to <paramref name="change"/>, and writes the profile that it returns. Null means that
    /// there is nothing to write. A missing file is read as an empty profile.
    /// <para>
    /// The lock file has the name of the file with <c>.lock</c> at the end. It is empty and it stays.
    /// The new content replaces the file in one step, so a reader never sees a half-written file.
    /// </para>
    /// </summary>
    public static void Update(string path, TimeSpan lockTimeout, Func<EndpointProfile, EndpointProfile?> change)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        using var held = HoldLock(path + ".lock", lockTimeout);

        var stored = Read(path) ?? new EndpointProfile();
        if (change(stored) is { } next)
        {
            Replace(path, next);
        }
    }

    /// <summary>
    /// Opens the lock file for this caller alone. The operating system gives the file back when the
    /// stream closes, also when the process dies. So a lock never stays behind, and the file is never deleted:
    /// a delete would let two callers hold two files with the same name.
    /// </summary>
    private static FileStream HoldLock(string path, TimeSpan timeout)
    {
        var waited = Stopwatch.StartNew();

        while (true)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, bufferSize: 1);
            }
            catch (IOException exception)
            {
                if (waited.Elapsed >= timeout)
                {
                    throw new IOException(
                        $"The lock file '{path}' could not be opened within {timeout.TotalSeconds:0.#} seconds. " +
                        "Most often another instance holds it.",
                        exception);
                }
            }

            // Each caller waits another time, so that two of them do not try again in the same moment.
            Thread.Sleep(Random.Shared.Next(10, 40));
        }
    }

    /// <summary>
    /// Writes the new content to a file of its own and moves it over the file. So a person or another
    /// process that reads the file gets the old content or the new one, and never a part.
    /// </summary>
    private static void Replace(string path, EndpointProfile profile)
    {
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";

        try
        {
            Write(temporary, profile);

            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    File.Move(temporary, path, overwrite: true);
                    return;
                }
                catch (Exception exception) when (
                    exception is IOException or UnauthorizedAccessException && attempt < ReplaceAttempts)
                {
                    // On Windows the move fails while a reader has the file open. A read is short.
                    Thread.Sleep(50);
                }
            }
        }
        catch
        {
            TryDelete(temporary);
            throw;
        }
    }

    /// <summary>Returns one line of <see cref="DroppedKey"/>, for example <c>GET /products: 9950 accesses</c>.</summary>
    internal static string FormatDropped(string endpoint, long count) =>
        string.Create(CultureInfo.InvariantCulture, $"{endpoint}: {count} {(count == 1 ? "access" : "accesses")}");

    /// <summary>Reads one line of <see cref="DroppedKey"/>. The endpoint is all text before the last number.</summary>
    internal static bool TryReadDropped(string? line, out string endpoint, out long count)
    {
        endpoint = "";
        count = 0;

        if (line is null || DroppedLine().Match(line) is not { Success: true } match
            || !long.TryParse(match.Groups["count"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out count))
        {
            return false;
        }

        endpoint = match.Groups["endpoint"].Value;
        return true;
    }

    // "GET /products: 9950 accesses" gives the endpoint "GET /products" and the number 9950.
    // An endpoint key can have ": " in it, for example "(controller: Home, action: Secret)".
    [GeneratedRegex(@"\A(?<endpoint>.+): (?<count>[0-9]+) access(es)?\z")]
    private static partial Regex DroppedLine();

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The first error says more, and it is the one that is thrown.
        }
    }
}
