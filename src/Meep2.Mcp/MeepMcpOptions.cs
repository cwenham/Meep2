using Meep2.Shared;

namespace Meep2.Mcp;

/// <summary>What the control server may do. Observe is the default; everything else is opt-in.</summary>
[Flags]
public enum MeepMcpAllow
{
    None = 0,
    /// <summary>See what is running: status, lists, graphs, counts and source.</summary>
    Observe = 1,
    /// <summary>Put a message into a running module.</summary>
    Inject = 2,
    /// <summary>Start, stop and reload pipelines.</summary>
    Control = 4,
    /// <summary>Read a pipeline's saved state.</summary>
    State = 8,
    /// <summary>Read the messages passing a module, as a tap does. Needs Observe too.</summary>
    Content = 16,
}

/// <summary>The command line options for meep-mcp.</summary>
public sealed record MeepMcpOptions
{
    /// <summary>What it may do; <see cref="MeepMcpAllow.Observe"/> unless <c>--allow</c> says otherwise.</summary>
    public MeepMcpAllow Allow { get; init; } = MeepMcpAllow.Observe;

    /// <summary>The one pipeline every tool is limited to, or null for all of them.</summary>
    public string? Pipeline { get; init; }

    /// <summary>The folder a pipeline started by <c>meep_start</c> must be under, or null for anywhere.</summary>
    public string? Root { get; init; }

    /// <summary>Whether every permission in <paramref name="permission"/> is allowed.</summary>
    public bool Allows(MeepMcpAllow permission) => (Allow & permission) == permission;

    /// <summary>
    /// Why <c>meep_start</c> isn't offered though control is allowed, as a sentence for standard error, or null if it
    /// is offered or control isn't allowed: it starts only files under <see cref="Root"/> (Q649, Q680).
    /// </summary>
    public string? WhyNoStart => Allows(MeepMcpAllow.Control) && Root is null
        ? "meep_start is left out, since --allow=control was given without --root=FOLDER, the folder it may start pipeline files from. meep_stop and meep_reload are offered."
        : null;

    /// <summary>Reads <c>--allow</c>, <c>--pipeline</c> and <c>--root</c>.</summary>
    /// <exception cref="ArgumentException">An option is missing its value, or a name isn't known.</exception>
    public static MeepMcpOptions Parse(IReadOnlyList<string> args)
    {
        var options = new MeepMcpOptions();
        var allowGiven = false;
        for (var i = 0; i < args.Count; i++)
        {
            var (name, value) = Split(args, ref i);
            switch (name)
            {
                case "--allow":
                    if (allowGiven)
                        throw new ArgumentException("--allow may be given only once.");
                    options = options with { Allow = ParseAllow(value) };
                    allowGiven = true;
                    break;
                case "--pipeline":
                    if (string.IsNullOrWhiteSpace(value))
                        throw new ArgumentException("--pipeline needs a pipeline name.");
                    options = options with { Pipeline = value.Trim() };
                    break;
                case "--root":
                    if (!Path.IsPathRooted(HomeFolder.Expand(value)))
                        throw new ArgumentException("--root needs an absolute folder.");
                    options = options with { Root = Path.GetFullPath(HomeFolder.Expand(value)) };
                    break;
                case "--http":
                    throw new ArgumentException("meep-mcp's HTTP mode isn't built yet; use stdio, which Claude Desktop and IDE clients launch.");
                default:
                    throw new ArgumentException($"Unknown option '{name}'. Try --help.");
            }
        }
        return options;
    }

    /// <summary>The help a person sees when they run <c>meep-mcp --help</c>.</summary>
    public static string Usage => """
        meep-mcp — the control-plane MCP server for Meep.

        It speaks MCP over stdio and talks to the Meep daemon through its control socket, or the daemon
        MEEP_DAEMON names. It is read-only unless an option says otherwise.

        Usage:
          meep-mcp [--allow=LIST] [--pipeline=NAME] [--root=FOLDER]
          meep-mcp pipelines [--servers=FILE] [--http[=URL] --http-token=NAME]

        Options:
          --allow=LIST       What it may do, comma or space separated. Default: observe.
                             observe  status, lists, graphs, counts and source
                             inject   put a message into a running module
                             control  start (with --root), stop and reload pipelines
                             state    read a pipeline's saved state
                             content  read messages through a tap; needs observe too
          --pipeline=NAME    Restrict every tool to one pipeline.
          --root=FOLDER      The folder meep_start may start pipeline files from. Without it,
                             --allow=control offers stop and reload but not start.
          --help, -h         Show this help.
          --version          Show the version.

        The daemon is found from MEEP_DAEMON, MEEP_CREDENTIAL, MEEP_IDENTITY, MEEP_CLIENT_CERTIFICATE,
        MEEP_CLIENT_KEY and MEEP_DAEMON_CA, or the local socket in $MEEP_HOME/daemon/meep.sock
        (default ~/.meep). Stdout belongs to MCP: diagnostics go to stderr.
        """;

    private static (string Name, string Value) Split(IReadOnlyList<string> args, ref int index)
    {
        var arg = args[index];
        var equals = arg.IndexOf('=');
        if (equals > 0)
            return (arg[..equals], arg[(equals + 1)..]);
        if (arg is "--allow" or "--pipeline" or "--root")
        {
            if (index + 1 >= args.Count)
                throw new ArgumentException($"{arg} needs a value.");
            return (arg, args[++index]);
        }
        return (arg, "");
    }

    private static MeepMcpAllow ParseAllow(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("--allow needs at least one of observe, inject, control, state or content.");
        var allow = MeepMcpAllow.None;
        foreach (var name in value.Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            allow |= name.ToLowerInvariant() switch
            {
                "observe" => MeepMcpAllow.Observe,
                "inject" => MeepMcpAllow.Inject,
                "control" => MeepMcpAllow.Control,
                "state" => MeepMcpAllow.State,
                "content" => MeepMcpAllow.Content,
                _ => throw new ArgumentException($"Unknown --allow value '{name}'. Use observe, inject, control, state or content."),
            };
        }
        return allow;
    }
}
