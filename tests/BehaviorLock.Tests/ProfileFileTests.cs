using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BehaviorLock.Tests;

/// <summary>
/// The guard reads the profile, the approved file and the pending file with one reader. A file that is not a
/// profile gives an error that names the file, the place of the problem and what to do. Every file that the
/// guard writes has the key <c>$format</c> first, and the key is never an endpoint.
/// </summary>
public sealed class ProfileFileTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("behaviorlock-").FullName;

    private string ProfilePath => Path.Combine(_directory, "behavior.lock.json");

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Theory]
    [InlineData("""{ "GET /a": [ "sql: SELECT 1", ] }""", "is not valid JSON at line 1, position 32: ")]
    [InlineData("""{ "GET /a": [ "sql: SELECT 1" ] } { }""", "is not valid JSON at line 1, position 35")]
    [InlineData("", "the file is empty")]
    [InlineData(" \r\n ", "the file is empty")]
    [InlineData("""[ "sql: SELECT 1" ]""", "line 1, position 1: the file must be a JSON object with a list of entries for each endpoint")]
    [InlineData("42", "the file must be a JSON object with a list of entries for each endpoint, like { \"GET /products\": [ \"sql: SELECT * FROM Products\" ] }, but it is a number")]
    [InlineData("""{ "GET /a": [ 1 ] }""", "line 1, position 15: each entry of 'GET /a' must be a string, but entry 1 is a number")]
    [InlineData("""{ "GET /a": [ "sql: SELECT 1", true ] }""", "each entry of 'GET /a' must be a string, but entry 2 is true")]
    [InlineData("""{ "GET /a": [ "sql: SELECT 1", null ] }""", "each entry of 'GET /a' must be a string, but entry 2 is null")]
    [InlineData("""{ "GET /a": [ [ "sql: SELECT 1" ] ] }""", "each entry of 'GET /a' must be a string, but entry 1 is a list")]
    [InlineData("""{ "GET /a": null }""", "the value of 'GET /a' must be a list of strings, but it is null")]
    [InlineData("""{ "GET /a": "sql: SELECT 1" }""", "the value of 'GET /a' must be a list of strings, but it is a string")]
    [InlineData("""{ "GET /a": { "sql": "SELECT 1" } }""", "the value of 'GET /a' must be a list of strings, but it is an object")]
    [InlineData("""{ "GET /a": [ "sql SELECT 1" ] }""", "the entry 'sql SELECT 1' of 'GET /a' does not have the form 'kind: key'")]
    [InlineData("""{ "GET /a": [ ": SELECT 1" ] }""", "does not have the form 'kind: key'")]
    [InlineData("""{ "GET /a": [ "" ] }""", "the entry '' of 'GET /a' does not have the form 'kind: key'")]
    [InlineData("""{ "GET /a": [], "GET /a": [] }""", "line 1, position 17: the key 'GET /a' is in the file twice")]
    [InlineData("""{ "$format": [ "two" ] }""", "the key $format must have one whole number of 1 or more, like [ \"2\" ]")]
    [InlineData("""{ "$format": [ "0" ] }""", "the key $format must have one whole number")]
    [InlineData("""{ "$format": [ "2", "3" ] }""", "the key $format must have one whole number")]
    [InlineData("""{ "$format": [] }""", "the key $format must have one whole number")]
    [InlineData("""{ "$format": 2 }""", "the value of '$format' must be a list of strings, but it is a number")]
    public void A_file_that_is_not_a_profile_gives_an_error_with_its_path_and_the_problem(string content, string problem)
    {
        File.WriteAllText(ProfilePath, content);

        var exception = Assert.Throws<InvalidDataException>(() => ProfileStore().Load());

        Assert.StartsWith($"BehaviorLock cannot read the profile file '{ProfilePath}': ", exception.Message);
        Assert.Contains(problem, exception.Message);
        Assert.EndsWith("Correct the file, or delete it and record the profile again in Learn mode", exception.Message);
    }

    [Fact]
    public void The_place_of_a_JSON_error_counts_lines_and_positions_from_1()
    {
        File.WriteAllText(ProfilePath, "{\n  \"GET /a\": [\n    \"sql: SELECT 1\"\n  }\n}\n");

        var exception = Assert.Throws<InvalidDataException>(() => ProfileStore().Load());

        Assert.Contains($"'{ProfilePath}': it is not valid JSON at line 4, position 3: '}}' is invalid", exception.Message);
        Assert.DoesNotContain("LineNumber", exception.Message);
        Assert.IsType<System.Text.Json.JsonException>(exception.InnerException, exactMatch: false);
    }

    [Fact]
    public void The_place_of_a_wrong_entry_is_its_line_and_position()
    {
        File.WriteAllText(ProfilePath, "{\n  \"GET /a\": [\n    \"sql: SELECT 1\",\n    7\n  ]\n}\n");

        var exception = Assert.Throws<InvalidDataException>(() => ProfileStore().Load());

        Assert.Contains("line 4, position 5: each entry of 'GET /a' must be a string, but entry 2 is a number", exception.Message);
    }

    [Fact]
    public void The_approved_file_and_the_pending_file_have_their_own_name_and_advice()
    {
        var approved = Path.Combine(_directory, "approved.json");
        var pending = Path.Combine(_directory, "pending.json");
        File.WriteAllText(approved, "{ broken");
        File.WriteAllText(pending, "{ broken");
        var options = new BehaviorLockOptions { Mode = GuardMode.Enforce, ApprovedPath = approved, PendingPath = pending };

        var approvedError = Assert.Throws<InvalidDataException>(() =>
            new ApprovedAccesses(Options.Create(options), new ContentRoot(_directory), NullLogger<ApprovedAccesses>.Instance)
                .AddTo(new EndpointProfile()));
        var pendingError = Assert.Throws<InvalidDataException>(() =>
            new JsonFilePendingStore(Options.Create(options), new ContentRoot(_directory)).Load());

        Assert.StartsWith($"BehaviorLock cannot read the approved file '{approved}': it is not valid JSON at line 1", approvedError.Message);
        Assert.EndsWith("Correct the file. It has the format of the profile: { \"GET /products\": [ \"sql: SELECT * FROM Products\" ] }", approvedError.Message);
        Assert.StartsWith($"BehaviorLock cannot read the pending file '{pending}': it is not valid JSON at line 1", pendingError.Message);
        Assert.EndsWith("Correct the file, or delete it. The guard then writes a new one", pendingError.Message);
    }

    [Fact]
    public void A_file_with_a_byte_order_mark_is_read()
    {
        File.WriteAllText(ProfilePath, """{ "GET /a": [ "sql: SELECT 1" ] }""", new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        Assert.Equal(0xEF, File.ReadAllBytes(ProfilePath)[0]);

        var profile = ProfileStore().Load();

        Assert.True(profile.IsAllowed("GET /a", ResourceAccess.Sql("SELECT 1")));
    }

    [Fact]
    public void An_entry_of_an_unknown_kind_is_kept_and_allows_nothing_else()
    {
        // A newer version or a person can write a kind that this version does not know. The guard never makes an
        // access of that kind, so the entry matches nothing. It does not stop the start.
        File.WriteAllText(ProfilePath, """{ "GET /a": [ "file: read /etc/passwd", "sql: SELECT 1", "rows: up to many from SELECT 1" ] }""");

        var profile = ProfileStore().Load();

        Assert.Equal(["file: read /etc/passwd", "rows: up to many from SELECT 1", "sql: SELECT 1"], profile.ToDictionary()["GET /a"]);
        Assert.True(profile.IsAllowed("GET /a", ResourceAccess.Sql("SELECT 1")));
        Assert.False(profile.IsAllowed("GET /a", ResourceAccess.Rows("SELECT 1", 1)));
    }

    [Fact]
    public void A_saved_profile_has_the_format_first_and_reads_it_back()
    {
        var recording = new EndpointProfile();
        recording.Allow("GET /a", ResourceAccess.Sql("SELECT 1"));
        recording.AddDatabase("Npgsql");

        ProfileStore().Save(recording);

        var text = File.ReadAllText(ProfilePath).ReplaceLineEndings("\n");
        Assert.StartsWith("{\n  \"$format\": [\n    \"2\"\n  ],\n  \"$database\": [\n    \"Npgsql\"\n  ],\n  \"GET /a\": [", text);
        Assert.Equal(["GET /a"], WrittenFile.Read(ProfilePath).Keys.Where(key => !key.StartsWith('$')));

        var loaded = ProfileStore().Load();
        Assert.Equal(ProfileFile.CurrentFormat, loaded.Format);
        Assert.Equal(1, loaded.EndpointCount);
        Assert.False(loaded.ContainsEndpoint(ProfileFile.FormatKey));

        // A second save gives the same file, so the key gives no diff.
        ProfileStore().Save(recording);
        Assert.Equal(text, File.ReadAllText(ProfilePath).ReplaceLineEndings("\n"));
    }

    [Fact]
    public void A_file_without_the_key_has_the_format_of_version_0_3_0()
    {
        File.WriteAllText(ProfilePath, """{ "$database": [ "Npgsql" ], "GET /a": [ "sql: SELECT 1" ] }""");

        var profile = ProfileStore().Load();

        Assert.Equal(ProfileFile.FormatWithoutKey, profile.Format);
        Assert.Equal(1, profile.Format);
        Assert.True(profile.IsAllowed("GET /a", ResourceAccess.Sql("SELECT 1")));
    }

    [Theory]
    [InlineData("{}", null)]
    [InlineData("""{ "$database": [ "Npgsql" ] }""", null)]
    [InlineData("""{ "$format": [ "2" ] }""", 2)]
    [InlineData("""{ "$format": [ "7" ], "GET /a": [] }""", 7)]
    public void A_file_without_endpoints_has_a_format_only_when_it_says_it(string content, int? format)
    {
        File.WriteAllText(ProfilePath, content);

        Assert.Equal(format, ProfileStore().Load().Format);
    }

    [Fact]
    public void A_missing_file_has_no_format()
    {
        Assert.Null(ProfileStore().Load().Format);
    }

    [Fact]
    public void The_format_key_of_the_approved_file_is_not_an_endpoint()
    {
        // A person can copy a pending file, with its format key, to the approved file.
        var approved = Path.Combine(_directory, "approved.json");
        File.WriteAllText(approved, """{ "$format": [ "2" ], "GET /a": [ "sql: SELECT 2" ] }""");
        var options = new BehaviorLockOptions { Mode = GuardMode.Enforce, ApprovedPath = approved };
        var profile = new EndpointProfile();

        new ApprovedAccesses(Options.Create(options), new ContentRoot(_directory), NullLogger<ApprovedAccesses>.Instance).AddTo(profile);

        Assert.Equal(["GET /a"], profile.EndpointKeys);
        Assert.Equal(1, profile.AccessCount);
    }

    [Fact]
    public void A_newer_format_in_the_approved_file_or_the_pending_file_does_not_stop_the_read()
    {
        var approved = Path.Combine(_directory, "approved.json");
        var pending = Path.Combine(_directory, "pending.json");
        File.WriteAllText(approved, """{ "$format": [ "9" ], "GET /a": [ "sql: SELECT 2" ] }""");
        File.WriteAllText(pending, """{ "$format": [ "9" ], "GET /b": [ "sql: SELECT 3" ] }""");
        var options = new BehaviorLockOptions { Mode = GuardMode.Enforce, ApprovedPath = approved, PendingPath = pending };
        var profile = new EndpointProfile();

        new ApprovedAccesses(Options.Create(options), new ContentRoot(_directory), NullLogger<ApprovedAccesses>.Instance).AddTo(profile);
        var stored = new JsonFilePendingStore(Options.Create(options), new ContentRoot(_directory)).Load();

        Assert.True(profile.IsAllowed("GET /a", ResourceAccess.Sql("SELECT 2")));
        Assert.Equal(["GET /b"], stored.EndpointKeys);
    }

    [Fact]
    public void A_dropped_line_of_null_is_still_left_out()
    {
        File.WriteAllText(ProfilePath, """{ "$dropped": [ null, "GET /a: 3 accesses" ], "GET /a": [ "sql: SELECT 1" ] }""");

        var profile = ProfileStore().Load();

        Assert.Equal(KeyValuePair.Create("GET /a", 3L), Assert.Single(profile.DroppedAccesses));
    }

    private JsonFileProfileStore ProfileStore() =>
        new(Options.Create(new BehaviorLockOptions { ProfilePath = ProfilePath }), new ContentRoot(_directory));
}
