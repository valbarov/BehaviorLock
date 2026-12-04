using System.Net;
using System.Text.Json;

namespace BehaviorLock.Tests;

/// <summary>
/// The key of an endpoint on a conventional MVC route, where many actions share one route pattern.
/// See <see cref="ConventionalRouteApi"/>.
/// </summary>
public sealed class ConventionalRouteTests
{
    private const string HomeIndex = $"GET {ConventionalRouteApi.Route} (controller: Home, action: Index)";
    private const string HomeSecret = $"GET {ConventionalRouteApi.Route} (controller: Home, action: Secret)";
    private const string AdminDelete = $"GET {ConventionalRouteApi.Route} (controller: Admin, action: Delete)";

    // The keys of an attribute route and of a minimal API have only the method and the route pattern.
    private const string Attribute = "GET mvc/controller";
    private const string Minimal = "GET /minimal";

    // An endpoint that takes every HTTP method has * as the method in the coverage.
    private const string AnyMinimal = "* /any";
    private const string AnyAction = $"* {ConventionalRouteApi.Route} (controller: Home, action: Any)";

    [Fact]
    public async Task Each_action_of_a_conventional_route_has_its_own_key()
    {
        await using var api = await ConventionalRouteApi.StartAsync(GuardMode.Learn, "{}");

        foreach (var path in new[] { "/Home/Index", "/Home/Secret", "/Admin/Delete" })
        {
            await Send(api, path, HttpStatusCode.OK);
        }

        Assert.Equal(
            new[] { AdminDelete, HomeIndex, HomeSecret },
            api.Profile.ToDictionary().Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task An_attribute_route_and_a_minimal_api_keep_the_key_of_method_and_pattern()
    {
        await using var api = await ConventionalRouteApi.StartAsync(GuardMode.Learn, "{}");

        await Send(api, "/mvc/controller", HttpStatusCode.OK);
        await Send(api, "/minimal", HttpStatusCode.OK);

        Assert.Equal(new[] { Minimal, Attribute }, api.Profile.ToDictionary().Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task What_one_action_records_another_action_of_the_route_may_not_do_in_enforce_mode()
    {
        string profile;
        await using (var learn = await ConventionalRouteApi.StartAsync(GuardMode.Learn, "{}"))
        {
            await Send(learn, "/Home/Index", HttpStatusCode.OK);
            profile = JsonSerializer.Serialize(learn.Profile.ToDictionary());
        }

        await using var api = await ConventionalRouteApi.StartAsync(GuardMode.Enforce, profile);

        await Send(api, "/Home/Index", HttpStatusCode.OK);
        Assert.Empty(api.Violations.Items);

        // The same access as Index, on the same route pattern and with the same HTTP method.
        await Send(api, "/Home/Secret", HttpStatusCode.Forbidden);
        await Send(api, "/Admin/Delete", HttpStatusCode.Forbidden);

        Assert.Equal(
            new[] { HomeSecret, AdminDelete },
            api.Violations.Items.Select(violation => violation.Endpoint).Distinct());
        Assert.All(api.Violations.Items, violation => Assert.True(violation.Blocked));
    }

    [Fact]
    public async Task The_coverage_uses_the_keys_of_the_guard()
    {
        await using var api = await ConventionalRouteApi.StartAsync(GuardMode.Learn, "{}");

        // mvc/action is the second action of the attribute-routed controller.
        Assert.Equal(
            [AnyMinimal, AnyAction, Minimal, "GET mvc/action", Attribute, AdminDelete, HomeIndex, HomeSecret],
            EndpointCoverage.FindUnprofiled(api.Services));

        foreach (var path in new[]
        {
            "/Home/Index", "/Home/Secret", "/Home/Any", "/Admin/Delete", "/minimal", "/any", "/mvc/action", "/mvc/controller",
        })
        {
            await Send(api, path, HttpStatusCode.OK);
        }

        Assert.Empty(EndpointCoverage.FindUnprofiled(api.Services));
    }

    private static async Task Send(ConventionalRouteApi api, string path, HttpStatusCode expected)
    {
        using var response = await api.Client.GetAsync(path);

        Assert.Equal(expected, response.StatusCode);
    }
}
