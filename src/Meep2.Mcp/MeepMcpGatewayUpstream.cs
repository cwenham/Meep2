using Meep2.Shared;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Meep2.Mcp;

/// <summary>One tool as an upstream presents it, plus the call that runs it there.</summary>
/// <param name="Name">The tool's name on its own server, before namespacing.</param>
/// <param name="Definition">The tool's protocol definition, including its input and output schemas and annotations.</param>
/// <param name="Call">Calls the tool on the upstream, with the arguments the gateway received.</param>
public sealed record GatewayToolDefinition(
    string Name,
    Tool Definition,
    Func<IReadOnlyDictionary<string, object?>, CancellationToken, ValueTask<CallToolResult>> Call);

/// <summary>One pipeline's MCP server, connected and ready to answer tool calls.</summary>
public interface IMcpGatewayUpstream : IAsyncDisposable
{
    /// <summary>The short name from the config, used as the namespace.</summary>
    string Name { get; }

    /// <summary>The tools the upstream advertised when the gateway connected.</summary>
    IReadOnlyList<GatewayToolDefinition> Tools { get; }
}

/// <summary>The HTTP upstream: the official MCP client over Streamable HTTP, with an optional bearer token.</summary>
public sealed class HttpMcpGatewayUpstream : IMcpGatewayUpstream
{
    private readonly McpClient _client;

    private HttpMcpGatewayUpstream(string name, McpClient client, IReadOnlyList<GatewayToolDefinition> tools)
    {
        Name = name;
        _client = client;
        Tools = tools;
    }

    /// <inheritdoc/>
    public string Name { get; }

    /// <inheritdoc/>
    public IReadOnlyList<GatewayToolDefinition> Tools { get; }

    /// <summary>Connects to a pipeline's <c>Serve.MCP</c> endpoint and lists its tools.</summary>
    /// <param name="server">The validated server entry.</param>
    /// <param name="token">The bearer token, already read from the vault, or null.</param>
    /// <param name="cancellationToken">Cancels connecting and listing.</param>
    public static async Task<HttpMcpGatewayUpstream> ConnectAsync(
        GatewayServer server,
        string? token,
        CancellationToken cancellationToken = default)
    {
        if (server.Endpoint is not { } endpoint)
            throw new MeepMcpConfigException($"The server \"{server.Name}\" has no parsed endpoint.");
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (token is { Length: > 0 })
            headers["Authorization"] = "Bearer " + token;

        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = endpoint,
            Name = server.Name,
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = headers,
        }, new HttpClient(new SocketsHttpHandler { Proxy = ProxyToOthers.Usual }), loggerFactory: null, ownsHttpClient: true); // the token isn't for a proxy to read

        McpClient? client = null;
        try
        {
            client = await McpClient.CreateAsync(
                transport,
                new McpClientOptions
                {
                    ClientInfo = new Implementation { Name = "meep-mcp", Version = VersionOf() },
                },
                loggerFactory: null,
                cancellationToken).ConfigureAwait(false);

            var tools = await client.ListToolsAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            var definitions = new List<GatewayToolDefinition>(tools.Count);
            foreach (var tool in tools)
            {
                definitions.Add(new GatewayToolDefinition(
                    tool.ProtocolTool.Name,
                    tool.ProtocolTool,
                    (arguments, callToken) => CallAsync(tool, arguments, callToken)));
            }
            return new HttpMcpGatewayUpstream(server.Name, client, definitions);
        }
        catch
        {
            if (client is not null)
                await client.DisposeAsync().ConfigureAwait(false);
            else
                await transport.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <inheritdoc/>
    public ValueTask DisposeAsync() => _client.DisposeAsync();

    private static ValueTask<CallToolResult> CallAsync(
        McpClientTool tool,
        IReadOnlyDictionary<string, object?> arguments,
        CancellationToken cancellationToken) =>
        tool.CallAsync(arguments, progress: null, options: null, cancellationToken);

    private static string VersionOf() =>
        typeof(HttpMcpGatewayUpstream).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
}
