namespace BehaviorLock.Tool.Tests;

/// <summary>
/// An address of the allowlist has one form only, so that the same host cannot appear twice, and so that
/// no text of a profile gets into the output without a check.
/// </summary>
public sealed class DestinationTests
{
    [Theory]
    [InlineData("https://hooks.example.com", "hooks.example.com:443")]
    [InlineData("http://hooks.example.com", "hooks.example.com:80")]
    [InlineData("https://HOOKS.Example.COM:8443", "hooks.example.com:8443")]
    [InlineData("https://hooks.example.com.", "hooks.example.com:443")]
    [InlineData("https://bücher.example", "xn--bcher-kva.example:443")]
    [InlineData("http://10.0.0.5:8080", "10.0.0.5:8080")]
    [InlineData("http://2130706433", "127.0.0.1:80")]
    [InlineData("https://[2001:DB8:0:0:0:0:0:1]", "[2001:db8::1]:443")]
    [InlineData("http://service_a.internal", "service_a.internal:80")]
    public void An_authority_of_a_profile_gets_one_form(string authority, string expected)
    {
        Assert.Equal(expected, Destination.FromAuthority(authority)?.ToString());
    }

    [Theory]
    [InlineData("hooks.example.com")]
    [InlineData("//hooks.example.com")]
    [InlineData("ftp://hooks.example.com")]
    [InlineData("https://hooks.example.com/")]
    [InlineData("https://hooks.example.com/path")]
    [InlineData("https://hooks.example.com?x=1")]
    [InlineData("https://hooks.example.com#x")]
    [InlineData("https://user:secret@hooks.example.com")]
    [InlineData("https://")]
    [InlineData("")]
    public void A_text_that_is_not_a_plain_authority_is_refused(string authority)
    {
        Assert.Null(Destination.FromAuthority(authority));
    }

    [Theory]
    [InlineData("localhost", true)]
    [InlineData("api.localhost", true)]
    [InlineData("127.0.0.1", true)]
    [InlineData("127.8.8.8", true)]
    [InlineData("::1", true)]
    [InlineData("localhost.example.com", false)]
    [InlineData("10.0.0.1", false)]
    public void An_address_of_the_machine_itself_is_known(string host, bool loopback)
    {
        Assert.Equal(loopback, new Destination(host, 80).IsLoopback);
    }

    [Theory]
    [InlineData("inventory", true)]
    [InlineData("inventory.shop.svc", true)]
    [InlineData("inventory.shop.svc.cluster.local", true)]
    [InlineData("inventory.example.com", false)]
    [InlineData("localhost", false)]
    [InlineData("10.0.0.1", false)]
    public void A_name_of_a_cluster_service_is_known(string host, bool cluster)
    {
        Assert.Equal(cluster, new Destination(host, 80).IsClusterName);
    }

    [Fact]
    public void Addresses_are_sorted_by_host_and_then_by_port()
    {
        Destination[] sorted = [new("b.example", 80), new("a.example", 8080), new("a.example", 443)];
        Array.Sort(sorted);

        Assert.Equal(["a.example:443", "a.example:8080", "b.example:80"], sorted.Select(destination => destination.ToString()));
    }
}
