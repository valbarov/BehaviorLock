using System.Reflection;

namespace BehaviorLock.Tool;

/// <summary>A problem that the user of the tool can correct. Its message is written without a stack trace.</summary>
internal sealed class ToolException(string message) : Exception(message);

/// <summary>Reads the command line and runs the command. The exit code is 0 for success and 1 for a problem.</summary>
internal static class Cli
{
    private const string Help =
        """
        behaviorlock: tools for the profile files of BehaviorLock

        Commands:
          egress    Turns the outbound calls of a profile into an egress allowlist for the network.

        Run "behaviorlock <command> --help" for the options of a command.

        """;

    public static int Run(string[] args, TextWriter output, TextWriter error)
    {
        try
        {
            switch (args.FirstOrDefault())
            {
                case null:
                    error.Write(Text(Help));
                    return 1;

                case "--help" or "-h" or "help":
                    output.Write(Text(Help));
                    return 0;

                case "--version":
                    output.Write(Version() + "\n");
                    return 0;

                case "egress":
                    return EgressCommand.Run(args[1..], output, error);

                default:
                    throw new ToolException($"'{args[0]}' is not a command. Run \"behaviorlock --help\" for the list.");
            }
        }
        catch (ToolException problem)
        {
            error.Write($"behaviorlock: {problem.Message}\n");
            return 1;
        }
    }

    /// <summary>The source file can have the line ends of Windows. The output always has the line ends of Unix.</summary>
    internal static string Text(string text) => text.ReplaceLineEndings("\n");

    private static string Version()
    {
        var version = typeof(Cli).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";

        // The build adds the commit after a plus sign.
        var plus = version.IndexOf('+');
        return plus < 0 ? version : version[..plus];
    }
}
