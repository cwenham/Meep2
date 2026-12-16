using ModelContextProtocol.Server;

namespace Meep2.Mcp;

/// <summary>The tools that are exposed, chosen by what the server may do. A disallowed tool isn't listed at all.</summary>
public static class MeepMcpTools
{
    /// <summary>Builds the tools for <paramref name="control"/>'s options.</summary>
    public static IReadOnlyList<McpServerTool> Build(MeepControl control)
    {
        var tools = new List<McpServerTool>();
        var options = control.Options;

        if (options.Allows(MeepMcpAllow.Observe))
        {
            tools.Add(Tool(
                (Func<CancellationToken, Task<string>>)control.StatusAsync,
                "meep_status",
                "The Meep daemon's version, process, socket, permissions and the pipelines it lists.",
                readOnly: true));

            tools.Add(Tool(
                (Func<CancellationToken, Task<string>>)control.PipelinesAsync,
                "meep_pipelines",
                "The pipelines the daemon runs, with their state and whether their files are watched.",
                readOnly: true));

            tools.Add(Tool(
                (Func<string, CancellationToken, Task<string>>)control.PipelineAsync,
                "meep_pipeline",
                "One pipeline's modules and their counts, with the counts of each link between them.",
                readOnly: true));

            tools.Add(Tool(
                (Func<string, CancellationToken, Task<string>>)control.GraphAsync,
                "meep_graph",
                "One pipeline as a graph: its modules, their parameters and spans, and the links between them.",
                readOnly: true));

            tools.Add(Tool(
                (Func<string, CancellationToken, Task<string>>)control.StatsAsync,
                "meep_stats",
                "One pipeline's counts now: modules' counts and each link's messages and errors.",
                readOnly: true));

            tools.Add(Tool(
                (Func<string, CancellationToken, Task<string>>)control.SourceAsync,
                "meep_source",
                "The Meeplang text a running pipeline was loaded from, with its path and whether it has unsaved edits.",
                readOnly: true));
        }

        if (options.Allows(MeepMcpAllow.Observe | MeepMcpAllow.Content))
        {
            tools.Add(Tool(
                (Func<string, string, int, int, string?, double, CancellationToken, Task<string>>)control.TapAsync,
                "meep_tap",
                "Samples the messages passing a module for a few seconds. Taps carry message content and headers, so they need content.",
                readOnly: true));
        }

        if (options.Allows(MeepMcpAllow.Inject))
        {
            tools.Add(Tool(
                (Func<string, string, string, bool, CancellationToken, Task<string>>)control.InjectAsync,
                "meep_inject",
                "Puts a text or JSON message into a running module, as meep inject does.",
                destructive: false));
        }

        if (options.Allows(MeepMcpAllow.Control))
        {
            // Only under a root (Q649, Q680): without one, a client could start any file this user can read.
            if (options.Root is not null)
            {
                tools.Add(Tool(
                    (Func<string, bool, bool, CancellationToken, Task<string>>)control.StartAsync,
                    "meep_start",
                    "Starts a pipeline from a .meep file under the allowed root. Starting changes what the daemon runs.",
                    destructive: false));
            }

            tools.Add(Tool(
                (Func<string, CancellationToken, Task<string>>)control.StopAsync,
                "meep_stop",
                "Stops a pipeline, letting messages already in it finish. This can stop something physical.",
                destructive: true,
                idempotent: true));

            tools.Add(Tool(
                (Func<string, bool, CancellationToken, Task<string>>)control.ReloadAsync,
                "meep_reload",
                "Reloads a pipeline from its file, keeping what can be kept.",
                destructive: false));
        }

        if (options.Allows(MeepMcpAllow.State))
        {
            tools.Add(Tool(
                (Func<string, bool, CancellationToken, Task<string>>)control.StateAsync,
                "meep_state",
                "Reads a pipeline's saved state, optionally with each container's entries. State may hold business data.",
                readOnly: true));
        }

        return tools;
    }

    private static McpServerTool Tool<TDelegate>(
        TDelegate handler,
        string name,
        string description,
        bool readOnly = false,
        bool destructive = false,
        bool idempotent = false)
        where TDelegate : Delegate =>
        McpServerTool.Create(handler, new McpServerToolCreateOptions
        {
            Name = name,
            Description = description,
            ReadOnly = readOnly,
            Destructive = destructive,
            Idempotent = idempotent,
            OpenWorld = false,
        });
}
