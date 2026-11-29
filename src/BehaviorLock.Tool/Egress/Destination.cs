using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace BehaviorLock.Tool;

/// <summary>
/// One address that the app may connect to: a host and a TCP port. The host is a DNS name in lower case
/// or an IP address, both without a port and without brackets.
/// </summary>
internal sealed partial record Destination(string Host, int Port) : IComparable<Destination>
{
    /// <summary>Null when the host is a DNS name.</summary>
    public IPAddress? Address { get; } = IPAddress.TryParse(Host, out var address) ? address : null;

    /// <summary>True for an address of the machine itself. A network policy never sees such a connection.</summary>
    public bool IsLoopback =>
        Address is not null
            ? IPAddress.IsLoopback(Address)
            : Host == "localhost" || Host.EndsWith(".localhost", StringComparison.Ordinal);

    /// <summary>
    /// True for a name that only the DNS of a Kubernetes cluster knows: a name without a dot, or a name
    /// below <c>svc</c> or <c>cluster.local</c>.
    /// </summary>
    public bool IsClusterName =>
        Address is null && !IsLoopback &&
        (!Host.Contains('.') ||
         Host.EndsWith(".svc", StringComparison.Ordinal) ||
         Host.EndsWith(".cluster.local", StringComparison.Ordinal));

    /// <summary>The form <c>host:port</c>. An IPv6 address is in brackets.</summary>
    public override string ToString() =>
        Address?.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{Host}]:{Port}" : $"{Host}:{Port}";

    public int CompareTo(Destination? other) =>
        other is null ? 1
        : string.CompareOrdinal(Host, other.Host) is var byHost and not 0 ? byHost
        : Port.CompareTo(other.Port);

    /// <summary>
    /// Reads the authority of an <c>http:</c> entry of a profile, for example <c>https://hooks.example.com</c>
    /// or <c>http://10.0.0.5:8080</c>. Returns null when the text is not such an authority.
    /// </summary>
    public static Destination? FromAuthority(string authority)
    {
        // The guard writes the scheme, the host and the port only. Anything more is not an entry of the guard.
        if (!Uri.TryCreate(authority, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") ||
            uri.PathAndQuery != "/" || uri.UserInfo.Length > 0 || uri.Fragment.Length > 0 ||
            authority.AsSpan(uri.Scheme.Length + 3).IndexOfAny('/', '\\') >= 0)
        {
            return null;
        }

        return Create(uri);
    }

    /// <summary>
    /// Reads the form <c>host:port</c> of the option <c>--allow</c>, for example <c>db.internal:5432</c> or
    /// <c>[2001:db8::1]:6379</c>. Returns null when the text does not have this form.
    /// </summary>
    public static Destination? FromHostAndPort(string text)
    {
        var colon = text.LastIndexOf(':');
        if (colon <= 0 ||
            !int.TryParse(text.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var port) ||
            port is < 1 or > 65535)
        {
            return null;
        }

        var host = text[..colon];
        if (!HostText().IsMatch(host) || !Uri.TryCreate($"http://{host}:{port}/", UriKind.Absolute, out var uri))
        {
            return null;
        }

        return Create(uri);
    }

    private static Destination? Create(Uri uri)
    {
        // The Uri class has already put an IPv4 address into its usual form, so "2130706433" is "127.0.0.1" here.
        switch (uri.HostNameType)
        {
            case UriHostNameType.IPv4:
                return new Destination(uri.Host, uri.Port);

            case UriHostNameType.IPv6:
                return IPAddress.TryParse(uri.Host.Trim('[', ']'), out var address)
                    ? new Destination(address.ToString(), uri.Port)
                    : null;

            case UriHostNameType.Dns:
                var name = uri.IdnHost.ToLowerInvariant().TrimEnd('.');
                return DnsName().IsMatch(name) ? new Destination(name, uri.Port) : null;

            default:
                return null;
        }
    }

    // The output formats put the host into YAML and JSON text. Only these characters get there.
    [GeneratedRegex(@"^[a-z0-9_]([a-z0-9_.-]*[a-z0-9_])?$")]
    private static partial Regex DnsName();

    [GeneratedRegex(@"^([A-Za-z0-9_.-]+|\[[0-9A-Fa-f:.]+\])$")]
    private static partial Regex HostText();
}
