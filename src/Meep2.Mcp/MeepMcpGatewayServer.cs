using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Meep2.Mcp;

/// <summary>The stdio MCP server that aggregates pipeline servers under namespaced tool names.</summary>
public static class MeepMcpGatewayServer
{
    /// <summary>The name MCP clients see.</summary>
    public const string Name = "meep-mcp pipelines";

    /// <summary>The instructions a client gets, saying what the namespaced tools are.</summary>
    public const string Instructions = """
        This gateway exposes tools from Meep pipelines. Each tool name starts with the pipeline server's configured
        name, such as home.lights.on. A tool call is sent to that pipeline's Serve.MCP endpoint and its answer is
        returned unchanged. The gateway does not add permissions: each pipeline's own gates decide what its tools do.
        """;

    /// <summary>Connects the configured pipelines and runs the aggregated server on stdin/stdout.</summary>
    public static async Task RunAsync(
        MeepMcpGatewayOptions options,
        Func<string, CancellationToken, ValueTask<string>>? token,
        CancellationToken cancellationToken = default)
    {
        await using var gateway = await MeepMcpGateway.ConnectAsync(options, token, cancellationToken).ConfigureAwait(false);
        var serverOptions = OptionsFor(gateway);
        var transport = new StdioServerTransport(serverOptions, loggerFactory: null);
        await using var server = McpServer.Create(transport, serverOptions, loggerFactory: null, serviceProvider: null);
        await server.RunAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The MCP server options for an already-connected gateway, for a transport other than stdio or a test.</summary>
    public static McpServerOptions OptionsFor(MeepMcpGateway gateway)
    {
        var collection = new McpServerPrimitiveCollection<McpServerTool>();
        foreach (var tool in gateway.BuildTools())
            collection.Add(tool);
        return new McpServerOptions
        {
            ServerInfo = new Implementation { Name = Name, Version = VersionOf() },
            Capabilities = new ServerCapabilities { Tools = new ToolsCapability() },
            ServerInstructions = Instructions,
            ToolCollection = collection,
        };
    }

    private static string VersionOf() =>
        typeof(MeepMcpGatewayServer).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
}
