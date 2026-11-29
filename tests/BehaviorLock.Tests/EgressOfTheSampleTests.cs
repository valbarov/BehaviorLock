extern alias tool;

using Cli = tool::BehaviorLock.Tool.Cli;

namespace BehaviorLock.Tests;

/// <summary>
/// The command <c>behaviorlock egress</c> with the recorded profile of the sample API.
/// <para>
/// This test is here and not in the tests of the tool, because <see cref="ProfileFixture"/> deletes that
/// profile and records it again in every test run. The tests of another project run at the same time, in
/// another process, so they can find the file missing or half written. In this collection the recording has
/// finished before the test starts.
/// </para>
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class EgressOfTheSampleTests(ProfileFixture fixture)
{
    [Fact]
    public void The_profile_of_the_sample_api_gives_its_two_hosts()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = Cli.Run(["egress", fixture.ProfilePath], output, error);

        Assert.Equal("", error.ToString());
        Assert.Equal(0, exitCode);
        Assert.Equal("hooks.example.com:443\npayments.example.com:443\n", output.ToString());
    }
}
