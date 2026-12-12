using Meep2.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Meep2.Mcp;

/// <summary>The stdio MCP server: its name, instructions, and the tools the current permissions expose.</summary>
public static class MeepMcpServer
{
    /// <summary>The name MCP clients see.</summary>
    public const string Name = "meep-mcp";

    /// <summary>The instructions a client gets, saying what the server is and that control is opt-in.</summary>
    public const string Instructions = """
        Meep runs pipelines written in Meeplang, a language of modules connected in a tree. Use the tools to see
        what is running and, if this server was started with the permission, to change it. meep_status is the
        daemon; meep_pipelines lists the pipelines; meep_pipeline, meep_graph, meep_stats and meep_source look at one.
        meep_tap samples what a module is doing and is off unless content is allowed. Starting, stopping and
        reloading need control; injecting a message needs inject; reading saved state needs state. An error from a
        tool is the daemon's own answer, not a protocol failure.
        """;

    /// <summary>Runs the server on stdin/stdout until <paramref name="cancellationToken"/> is cancelled.</summary>
    public static async Task RunAsync(MeepMcpOptions options, DaemonClient client, CancellationToken cancellationToken = default)
    {
        var control = new MeepControl(client, options);
        var collection = new McpServerPrimitiveCollection<McpServerTool>();
        foreach (var tool in MeepMcpTools.Build(control))
            collection.Add(tool);

        var serverOptions = new McpServerOptions
        {
            ServerInfo = new Implementation { Name = Name, Version = VersionOf() },
            Capabilities = new ServerCapabilities { Tools = new ToolsCapability() },
            ServerInstructions = Instructions,
            ToolCollection = collection,
        };

        // No logger factory: stdout belongs to the protocol, and this little server has nothing to report that a
        // client would want in the middle of its messages.
        var transport = new StdioServerTransport(serverOptions, loggerFactory: null);
        await using var server = McpServer.Create(transport, serverOptions, loggerFactory: null, serviceProvider: null);
        await server.RunAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string VersionOf() => typeof(MeepMcpServer).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
}
