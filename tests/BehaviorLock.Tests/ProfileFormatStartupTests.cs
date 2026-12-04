using System.Net;
using Microsoft.Extensions.Hosting;

namespace BehaviorLock.Tests;

/// <summary>
/// What the app does at the start with a profile that cannot be read, with a profile of another format, and with
/// Learn mode in production.
/// </summary>
public sealed class ProfileFormatStartupTests : IDisposable
{
    private const string OldProfile = """{ "GET /whoami": [ "caller: anonymous", "response: up to 10 bytes" ] }""";
    private const string CurrentProfile = """{ "$format": [ "2" ], "GET /whoami": [ "caller: anonymous", "response: up to 10 bytes" ] }""";
    private const string NewerProfile = """{ "$format": [ "3" ], "GET /whoami": [ "caller: anonymous", "response: up to 10 bytes" ] }""";

    private readonly string _directory = Directory.CreateTempSubdirectory("behaviorlock-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Theory]
    [InlineData(GuardMode.Enforce)]
    [InlineData(GuardMode.Audit)]
    public async Task The_app_does_not_start_with_a_profile_that_cannot_be_read(GuardMode mode)
    {
        // Never an empty profile in its place: in Enforce mode that would block every request without the reason,
        // and in Audit mode it would report every request.
        var path = Path.Combine(_directory, "behavior.lock.json");
        await File.WriteAllTextAsync(path, "{ \"GET /health\": [ \"caller: anonymous\" ");
        using var api = new GuardedApi(mode, path);

        var exception = Assert.Throws<InvalidDataException>(() => api.CreateClient());

        Assert.Contains($"BehaviorLock cannot read the profile file '{path}': it is not valid JSON at line 1", exception.Message);
    }

    [Fact]
    public async Task The_app_does_not_start_with_an_approved_file_that_cannot_be_read()
    {
        var profile = Path.Combine(_directory, "behavior.lock.json");
        var approved = Path.Combine(_directory, "approved.json");
        await File.WriteAllTextAsync(profile, CurrentProfile);
        await File.WriteAllTextAsync(approved, """{ "GET /health": [ 42 ] }""");
        using var api = new GuardedApi(GuardMode.Enforce, profile) { ApprovedPath = approved };

        var exception = Assert.Throws<InvalidDataException>(() => api.CreateClient());

        Assert.Contains($"'{approved}': line 1, position 20: each entry of 'GET /health' must be a string", exception.Message);
    }

    [Theory]
    [InlineData(GuardMode.Enforce)]
    [InlineData(GuardMode.Audit)]
    [InlineData(GuardMode.Off)]
    public async Task A_profile_of_version_0_3_0_loads_and_gives_one_warning(GuardMode mode)
    {
        await using var api = await TinyApi.StartAsync(mode, OldProfile);

        using var response = await api.GetAsync("/whoami");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var warning = Assert.Single(FormatWarnings(api.Logs));
        Assert.Contains("has the format 1, and this version writes the format 2. Record the profile again: ", warning);
        Assert.Contains("sql-batch:", warning);
        Assert.Contains("The changelog of BehaviorLock lists each change", warning);
    }

    [Fact]
    public async Task A_profile_of_the_current_format_gives_no_warning()
    {
        await using var api = await TinyApi.StartAsync(GuardMode.Enforce, CurrentProfile);

        Assert.Empty(FormatWarnings(api.Logs));
        Assert.Empty(api.Logs.Errors);
    }

    [Fact]
    public async Task A_profile_of_a_newer_format_stops_the_start_in_enforce_mode()
    {
        var path = Path.Combine(_directory, "behavior.lock.json");
        await File.WriteAllTextAsync(path, NewerProfile);
        using var api = new GuardedApi(GuardMode.Enforce, path);

        var exception = Assert.Throws<InvalidOperationException>(() => api.CreateClient());

        Assert.Contains(
            $"BehaviorLock mode is Enforce, but the profile at '{path}' has the format 3, and this version of BehaviorLock knows only the formats up to 2",
            exception.Message);
        Assert.Contains("an older version cannot check it safely", exception.Message);
    }

    [Theory]
    [InlineData(GuardMode.Audit)]
    [InlineData(GuardMode.Off)]
    public async Task A_profile_of_a_newer_format_gives_a_warning_in_the_other_modes(GuardMode mode)
    {
        await using var api = await TinyApi.StartAsync(mode, NewerProfile);

        var warning = Assert.Single(FormatWarnings(api.Logs));
        Assert.Contains($"BehaviorLock mode is {mode}, but the profile at ", warning);
        Assert.Contains("has the format 3", warning);
        Assert.EndsWith("Enforce mode does not start with this profile", warning);
    }

    [Fact]
    public async Task A_running_app_with_a_profile_of_a_newer_format_does_not_change_to_enforce_mode()
    {
        await using var api = await TinyApi.StartAsync(GuardMode.Audit, NewerProfile);

        api.ChangeMode(GuardMode.Enforce);

        Assert.Contains("The change to Enforce was refused: the profile at ", Assert.Single(api.Logs.Errors));
    }

    [Fact]
    public async Task The_format_key_is_not_an_endpoint()
    {
        await using var api = await TinyApi.StartAsync(GuardMode.Enforce, CurrentProfile);

        Assert.Equal(["GET /whoami"], api.Profile.EndpointKeys);
        Assert.DoesNotContain(ProfileFile.FormatKey, EndpointCoverage.FindUnprofiled(api.Services));
    }

    [Fact]
    public async Task Learn_mode_in_production_logs_an_error()
    {
        await using var api = await TinyApi.StartAsync(GuardMode.Learn, "{}", environment: Environments.Production);

        var error = Assert.Single(api.Logs.Errors);
        Assert.StartsWith("BehaviorLock mode is Learn in the Production environment.", error);
        Assert.Contains("the requests of an attacker become legal entries", error);
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Staging")]
    public async Task Learn_mode_in_another_environment_logs_no_error(string environment)
    {
        await using var api = await TinyApi.StartAsync(GuardMode.Learn, "{}", environment: environment);

        Assert.Empty(api.Logs.Errors);
    }

    [Theory]
    [InlineData(GuardMode.Audit)]
    [InlineData(GuardMode.Enforce)]
    public async Task Another_mode_in_production_logs_no_error(GuardMode mode)
    {
        await using var api = await TinyApi.StartAsync(mode, CurrentProfile, environment: Environments.Production);

        Assert.Empty(api.Logs.Errors);
    }

    [Fact]
    public void Learn_mode_in_production_does_not_start_when_it_is_not_allowed()
    {
        using var api = new GuardedApi(GuardMode.Learn, Path.Combine(_directory, "behavior.lock.json"))
        {
            Environment = Environments.Production,
            Configure = options => options.AllowLearnInProduction = false,
        };

        var exception = Assert.Throws<InvalidOperationException>(() => api.CreateClient());

        Assert.Contains("BehaviorLock mode is Learn, but the environment is Production and AllowLearnInProduction is false", exception.Message);
    }

    [Fact]
    public async Task The_option_does_not_change_learn_mode_in_development()
    {
        await using var api = new GuardedApi(GuardMode.Learn, Path.Combine(_directory, "behavior.lock.json"))
        {
            Configure = options => options.AllowLearnInProduction = false,
        };

        using var response = await api.CreateClient().GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static IEnumerable<string> FormatWarnings(CollectingLogs logs) =>
        logs.Warnings.Where(warning => warning.Contains("has the format"));
}
