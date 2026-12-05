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
/// Each file that the guard writes has the key <c>$format</c> first; see <see cref="CurrentFormat"/>.
/// The recorded profile also has the key <c>$database</c> with the databases it was recorded with.
/// The pending file can have the key <c>$dropped</c> with the accesses that it did not keep; see
/// <see cref="EndpointProfile.DroppedAccesses"/>. A file without these keys is read as before.
/// </summary>
internal static partial class ProfileFile
{
    /// <summary>
    /// The format of the files that this version writes. A file without <see cref="FormatKey"/> has the
    /// format <see cref="FormatWithoutKey"/>. Raise the number when the same code gives other entries, so that
    /// a profile of the old format must be recorded again. Add a line below for each number, and say what
    /// changed in the changelog.
    /// <list type="bullet">
    /// <item><description>
    /// 1: version 0.3.0 and older. The file has no <c>$format</c> key.
    /// </description></item>
    /// <item><description>
    /// 2: the key <c>$format</c>. The statements of a command with several statements are <c>sql-batch:</c>
    /// entries, not <c>sql:</c> entries. A command that changes rows has an <c>affected:</c> limit. The key of an
    /// action of a conventional MVC route names the controller and the action. Some SQL shapes changed:
    /// <c>$name</c>, <c>:name</c>, money, and names in brackets. The rows of a multi-row insert of EF Core, which
    /// end with their positions, are one row. The pending file can have <c>$dropped</c>.
    /// </description></item>
    /// </list>
    /// Every format must keep each key of the file a list of strings. So an older version can still read a
    /// newer file, see its format, and say that it cannot check it.
    /// </summary>
    internal const int CurrentFormat = 2;

    /// <summary>
    /// What a profile of an older format records in another way, for the warning at startup. Change it
    /// together with <see cref="CurrentFormat"/>.
    /// </summary>
    internal const string ChangesOfTheCurrentFormat =
        "the statements of a command with several statements are now sql-batch: entries, some SQL shapes changed, " +
        "a command that changes rows gets an affected: limit, and the actions of a conventional MVC route have new keys.";

    /// <summary>The format of a file without <see cref="FormatKey"/>: the format of version 0.3.0 and older.</summary>
    internal const int FormatWithoutKey = 1;

    /// <summary>
    /// The format of the file, as a list with one number, for example <c>"$format": [ "2" ]</c>. A list of
    /// strings, so that every file stays a map of string lists, and version 0.3.0 can still read the file.
    /// </summary>
    internal const string FormatKey = "$format";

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

    /// <summary>
    /// Returns null when the file does not exist. <see cref="EndpointProfile.Format"/> gets the format of the
    /// file. A file without <see cref="FormatKey"/> has <see cref="FormatWithoutKey"/>, but only when it has
    /// endpoints: a file without them has nothing that an older format could have recorded in another way.
    /// </summary>
    /// <exception cref="InvalidDataException">
    /// The file is not a profile. The message names the file and the place of the problem, and says what to do.
    /// </exception>
    public static EndpointProfile? Read(string path, ProfileFileKind kind)
    {
        lock (FileLock)
        {
            if (!File.Exists(path))
            {
                return null;
            }

            Dictionary<string, string[]> endpoints;
            int? format;
            try
            {
                (endpoints, format) = Parse(File.ReadAllBytes(path));
            }
            catch (FileProblem problem)
            {
                throw new InvalidDataException(
                    $"BehaviorLock cannot read the {Name(kind)} '{path}': {problem.Message}. {Advice(kind)}",
                    problem.InnerException);
            }

            // The keys are taken out of every file, so that they never count as endpoints. This also covers a
            // pending file that a person copies to the approved file.
            endpoints.Remove(FormatKey);
            endpoints.Remove(DatabaseKey, out var databases);
            endpoints.Remove(DroppedKey, out var dropped);

            var profile = new EndpointProfile(endpoints)
            {
                Format = format ?? (endpoints.Count > 0 ? FormatWithoutKey : null),
            };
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
        var sorted = profile.ToDictionary();
        if (profile.Databases.Count > 0)
        {
            sorted[DatabaseKey] = [.. profile.Databases];
        }

        var dropped = profile.DroppedAccesses;
        if (dropped.Count > 0)
        {
            sorted[DroppedKey] = dropped.Select(pair => FormatDropped(pair.Key, pair.Value)).ToArray();
        }

        // The format comes first, and the other keys in their sorted order, so that a diff stays small.
        var content = new OrderedDictionary<string, string[]>(StringComparer.Ordinal)
        {
            [FormatKey] = [CurrentFormat.ToString(CultureInfo.InvariantCulture)],
        };

        foreach (var (key, entries) in sorted)
        {
            content.TryAdd(key, entries);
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
    public static void Update(
        string path, ProfileFileKind kind, TimeSpan lockTimeout, Func<EndpointProfile, EndpointProfile?> change)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        using var held = HoldLock(path + ".lock", lockTimeout);

        var stored = Read(path, kind) ?? new EndpointProfile();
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

    private const string Example = """{ "GET /products": [ "sql: SELECT * FROM Products" ] }""";

    private static ReadOnlySpan<byte> Utf8Bom => [0xEF, 0xBB, 0xBF];

    /// <summary>
    /// Reads every key with its list of strings, and the number of <see cref="FormatKey"/>. The rules are
    /// those of JSON without comments and without a comma after the last item, as before. Each entry of an
    /// endpoint must have the form <c>kind: key</c>. A kind that this version does not know is kept: it matches
    /// no access, so it allows nothing.
    /// </summary>
    private static (Dictionary<string, string[]> Keys, int? Format) Parse(ReadOnlySpan<byte> json)
    {
        // Notepad and other editors on Windows can write a byte order mark at the start of the file.
        if (json.StartsWith(Utf8Bom))
        {
            json = json[Utf8Bom.Length..];
        }

        if (json.Trim(" \t\r\n"u8).IsEmpty)
        {
            throw new FileProblem("the file is empty. A file without entries has the content {}");
        }

        var keys = new Dictionary<string, string[]>(StringComparer.Ordinal);
        int? format = null;
        var reader = new Utf8JsonReader(json);

        try
        {
            reader.Read();
            if (reader.TokenType != JsonTokenType.StartObject)
            {
                throw Problem(json, reader.TokenStartIndex,
                    $"the file must be a JSON object with a list of entries for each endpoint, like {Example}, " +
                    $"but it is {Describe(reader.TokenType)}");
            }

            // The reader checks the JSON itself, so inside the object a key or the end comes next.
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var keyStart = reader.TokenStartIndex;
                var key = ReadString(json, ref reader);

                reader.Read();
                if (reader.TokenType != JsonTokenType.StartArray)
                {
                    throw Problem(json, reader.TokenStartIndex,
                        $"the value of '{key}' must be a list of strings, but it is {Describe(reader.TokenType)}");
                }

                var values = new List<string>();
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    // A line of $dropped that a person changed is left out, as before. It is only a count.
                    if (reader.TokenType == JsonTokenType.Null && key == DroppedKey)
                    {
                        continue;
                    }

                    if (reader.TokenType != JsonTokenType.String)
                    {
                        throw Problem(json, reader.TokenStartIndex,
                            $"each entry of '{key}' must be a string, but entry {values.Count + 1} is {Describe(reader.TokenType)}");
                    }

                    var entryStart = reader.TokenStartIndex;
                    var value = ReadString(json, ref reader);

                    // A reserved key has its own form, and an entry of an endpoint always has a kind.
                    if (!IsReserved(key) && value.IndexOf(": ", StringComparison.Ordinal) <= 0)
                    {
                        throw Problem(json, entryStart,
                            $"the entry '{value}' of '{key}' does not have the form 'kind: key', like 'sql: SELECT * FROM Products'");
                    }

                    values.Add(value);
                }

                if (!keys.TryAdd(key, [.. values]))
                {
                    throw Problem(json, keyStart, $"the key '{key}' is in the file twice");
                }

                if (key == FormatKey)
                {
                    format = ReadFormat(values) ?? throw Problem(json, keyStart,
                        $"the key {FormatKey} must have one whole number of 1 or more, like [ \"{CurrentFormat}\" ]");
                }
            }

            // Only white space may follow the object. Else the reader throws.
            reader.Read();
        }
        catch (JsonException exception)
        {
            throw new FileProblem(
                $"it is not valid JSON at line {exception.LineNumber + 1}, position {exception.BytePositionInLine + 1}: " +
                WithoutPlace(exception.Message),
                exception);
        }

        return (keys, format);
    }

    private static bool IsReserved(string key) => key is FormatKey or DatabaseKey or DroppedKey;

    private static int? ReadFormat(List<string> values) =>
        values is [var text] && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= 1
            ? number
            : null;

    private static string ReadString(ReadOnlySpan<byte> json, ref Utf8JsonReader reader)
    {
        try
        {
            return reader.GetString()!;
        }
        catch (InvalidOperationException exception)
        {
            throw Problem(json, reader.TokenStartIndex, "the text is not valid UTF-8. Save the file as UTF-8", exception);
        }
    }

    /// <summary>A problem at a place of the file. The line and the position count from 1, the position in bytes.</summary>
    private static FileProblem Problem(ReadOnlySpan<byte> json, long index, string text, Exception? inner = null)
    {
        var before = json[..(int)index];
        var line = before.Count((byte)'\n') + 1;
        var position = before.Length - before.LastIndexOf((byte)'\n');
        return new FileProblem($"line {line}, position {position}: {text}", inner);
    }

    private static string Describe(JsonTokenType token) => token switch
    {
        JsonTokenType.StartObject => "an object",
        JsonTokenType.StartArray => "a list",
        JsonTokenType.String => "a string",
        JsonTokenType.Number => "a number",
        JsonTokenType.True => "true",
        JsonTokenType.False => "false",
        _ => "null",
    };

    /// <summary>
    /// Takes the place out of a message of the JSON reader. The reader counts lines from 0, and the message
    /// of the guard already has the place, counted from 1. The caller adds the period at the end.
    /// </summary>
    private static string WithoutPlace(string message)
    {
        var place = message.IndexOf(" LineNumber: ", StringComparison.Ordinal);
        return (place < 0 ? message : message[..place]).TrimEnd('|', ' ', '.');
    }

    private static string Name(ProfileFileKind kind) => kind switch
    {
        ProfileFileKind.Approved => "approved file",
        ProfileFileKind.Pending => "pending file",
        _ => "profile file",
    };

    private static string Advice(ProfileFileKind kind) => kind switch
    {
        ProfileFileKind.Approved => "Correct the file. It has the format of the profile: " + Example,
        ProfileFileKind.Pending => "Correct the file, or delete it. The guard then writes a new one",
        _ => "Correct the file, or delete it and record the profile again in Learn mode",
    };

    /// <summary>Why a file is not a profile. Only <see cref="Read"/> sees it, and it adds the name of the file.</summary>
    private sealed class FileProblem(string message, Exception? inner = null) : Exception(message, inner);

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

/// <summary>Which file <see cref="ProfileFile"/> reads. It chooses the words of an error message.</summary>
internal enum ProfileFileKind
{
    /// <summary>The recorded profile.</summary>
    Profile,

    /// <summary>The approved file.</summary>
    Approved,

    /// <summary>The pending file.</summary>
    Pending,
}
