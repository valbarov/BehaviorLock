using System.Text.RegularExpressions;

namespace BehaviorLock.Tool;

/// <summary>
/// The command <c>egress</c>: reads the outbound calls of profile files and writes them as an allowlist
/// for the network. The network then blocks a connection that the guard inside the app cannot see, for
/// example from a raw socket or from native code.
/// </summary>
internal static partial class EgressCommand
{
    private const string Help =
        """
        behaviorlock egress: turns the outbound calls of a profile into an egress allowlist

        Usage:
          behaviorlock egress <file>... [options]

        Each file is a recorded profile (behavior.lock.json) or an approved file. The list has every
        host and port that an 'http:' entry of these files names, for all endpoints and scopes together.
        Never give the pending file: an attacker can choose its content.

        Options:
          --format <format>      list (default): one host:port per line.
                                 json: a list with the endpoints that call each address.
                                 cilium: a CiliumNetworkPolicy for Kubernetes.
          --allow <host:port>    An address that no profile has, for example the database. Can be given many times.
          --output <file>        Writes to this file. Without it, the result goes to the standard output.

        Options of the format cilium:
          --selector <key=value> A label of the pods of the app. Needed, and can be given many times.
          --name <name>          The name of the policy. The default is behaviorlock-egress.
          --namespace <name>     The namespace of the policy.
          --no-dns-rule          Leaves out the rule that allows DNS requests to kube-dns.

        """;

    public static int Run(string[] args, TextWriter output, TextWriter error)
    {
        var files = new List<string>();
        var allowed = new List<string>();
        var selector = new List<KeyValuePair<string, string>>();
        var format = "list";
        var name = "behaviorlock-egress";
        string? @namespace = null;
        string? outputPath = null;
        var dnsRule = true;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--help" or "-h":
                    output.Write(Cli.Text(Help));
                    return 0;

                case "--format":
                    format = ValueOf(args, ref i);
                    break;

                case "--allow":
                    allowed.Add(ValueOf(args, ref i));
                    break;

                case "--output":
                    outputPath = ValueOf(args, ref i);
                    break;

                case "--selector":
                    selector.Add(Label(ValueOf(args, ref i)));
                    break;

                case "--name":
                    name = ObjectName(ValueOf(args, ref i), "--name");
                    break;

                case "--namespace":
                    @namespace = ObjectName(ValueOf(args, ref i), "--namespace");
                    break;

                case "--no-dns-rule":
                    dnsRule = false;
                    break;

                case var option when option.StartsWith('-'):
                    throw new ToolException($"'{option}' is not an option of egress. Run \"behaviorlock egress --help\" for the list.");

                default:
                    files.Add(args[i]);
                    break;
            }
        }

        if (files.Count == 0)
        {
            throw new ToolException("Give at least one profile file, for example: behaviorlock egress behavior.lock.json");
        }

        var allowlist = new EgressAllowlist();
        foreach (var file in files)
        {
            allowlist.AddProfile(file);
        }

        foreach (var address in allowed)
        {
            allowlist.Allow(address);
        }

        var warnings = new List<string>();
        string result;
        switch (format)
        {
            case "list":
                result = EgressFormats.List(allowlist);
                break;

            case "json":
                result = EgressFormats.Json(allowlist);
                break;

            case "cilium":
                // A policy without a selector applies to every pod of the namespace. That must not happen by accident.
                if (selector.Count == 0)
                {
                    throw new ToolException(
                        "The format cilium needs the labels of the pods of the app, for example: --selector app=shop-api");
                }

                var sources = files.Select(Path.GetFileName).Concat(allowed.Select(address => $"--allow {address}")).ToList();
                result = EgressFormats.Cilium(
                    allowlist, new CiliumSettings(name, @namespace, selector, dnsRule, sources!), warnings);
                break;

            default:
                throw new ToolException($"'{format}' is not a format. Use list, json or cilium.");
        }

        foreach (var warning in warnings)
        {
            error.Write($"behaviorlock: warning: {warning}\n");
        }

        if (outputPath is null)
        {
            output.Write(result);
            return 0;
        }

        try
        {
            File.WriteAllText(outputPath, result);
        }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException)
        {
            throw new ToolException($"Cannot write the file '{outputPath}': {problem.Message}");
        }

        return 0;
    }

    private static string ValueOf(string[] args, ref int index)
    {
        if (index + 1 >= args.Length)
        {
            throw new ToolException($"The option {args[index]} needs a value.");
        }

        return args[++index];
    }

    // The values below go into YAML text, so only the characters that Kubernetes allows get there.
    private static KeyValuePair<string, string> Label(string text)
    {
        var equals = text.IndexOf('=');
        if (equals <= 0 || !LabelKey().IsMatch(text[..equals]) || !LabelValue().IsMatch(text[(equals + 1)..]))
        {
            throw new ToolException($"Cannot read the label '{text}' of --selector. Use the form key=value, for example app=shop-api.");
        }

        return new(text[..equals], text[(equals + 1)..]);
    }

    private static string ObjectName(string text, string option) =>
        KubernetesName().IsMatch(text)
            ? text
            : throw new ToolException(
                $"'{text}' is not a legal value of {option}. Use lower case letters, digits, '-' and '.', for example shop-api-egress.");

    [GeneratedRegex(@"^[A-Za-z0-9]([A-Za-z0-9_./:-]*[A-Za-z0-9])?$")]
    private static partial Regex LabelKey();

    [GeneratedRegex(@"^([A-Za-z0-9]([A-Za-z0-9_.-]*[A-Za-z0-9])?)?$")]
    private static partial Regex LabelValue();

    [GeneratedRegex(@"^[a-z0-9]([a-z0-9.-]*[a-z0-9])?$")]
    private static partial Regex KubernetesName();
}
