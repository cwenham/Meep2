using System.Text.Json;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Meep2.Mcp;

/// <summary>A namespaced pipeline tool, presented to the MCP client with the upstream's schema and run upstream.</summary>
internal sealed class GatewayToolFunction(string name, GatewayToolDefinition definition) : AIFunction
{
    /// <inheritdoc/>
    public override string Name => name;

    /// <inheritdoc/>
    public override string Description =>
        string.IsNullOrWhiteSpace(definition.Definition.Description) ? definition.Name : definition.Definition.Description;

    /// <inheritdoc/>
    public override JsonElement JsonSchema => definition.Definition.InputSchema;

    /// <inheritdoc/>
    public override JsonElement? ReturnJsonSchema => definition.Definition.OutputSchema;

    /// <inheritdoc/>
    protected override async ValueTask<object?> InvokeCoreAsync(
        AIFunctionArguments arguments,
        CancellationToken cancellationToken)
    {
        var values = new Dictionary<string, object?>(arguments.Count, StringComparer.Ordinal);
        foreach (var (key, value) in arguments)
            values[key] = value;
        return await definition.Call(values, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>The gateway's connected upstreams and the namespaced tools they expose.</summary>
public sealed class MeepMcpGateway : IAsyncDisposable
{
    private readonly IReadOnlyList<IMcpGatewayUpstream> _upstreams;

    /// <summary>Builds a gateway over already-connected upstreams, mostly for tests.</summary>
    public MeepMcpGateway(IReadOnlyList<IMcpGatewayUpstream> upstreams) => _upstreams = upstreams;

    /// <summary>Connects to every configured pipeline and lists its tools.</summary>
    /// <param name="options">The validated server list.</param>
    /// <param name="token">Reads a bearer token by vault secret name, or null when no server has a token.</param>
    /// <param name="cancellationToken">Cancels connecting.</param>
    /// <exception cref="MeepMcpConfigException">A server has a token but no token reader, or its tool names collide.</exception>
    public static async Task<MeepMcpGateway> ConnectAsync(
        MeepMcpGatewayOptions options,
        Func<string, CancellationToken, ValueTask<string>>? token,
        CancellationToken cancellationToken = default)
    {
        var upstreams = new List<IMcpGatewayUpstream>(options.Servers.Count);
        try
        {
            foreach (var server in options.Servers)
            {
                string? value = null;
                if (server.Token is { Length: > 0 } secret)
                {
                    if (token is null)
                        throw new MeepMcpConfigException($"The server \"{server.Name}\" has a token, but this gateway has no vault to read it from.");
                    value = await token(secret, cancellationToken).ConfigureAwait(false);
                }
                upstreams.Add(await HttpMcpGatewayUpstream.ConnectAsync(server, value, cancellationToken).ConfigureAwait(false));
            }
            return new MeepMcpGateway(upstreams);
        }
        catch
        {
            foreach (var upstream in upstreams)
                await upstream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>The namespaced tools, with the upstream's schema and annotations.</summary>
    /// <exception cref="MeepMcpConfigException">A tool name is invalid or two servers expose the same name.</exception>
    public IReadOnlyList<McpServerTool> BuildTools()
    {
        var tools = new List<McpServerTool>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var upstream in _upstreams)
        {
            foreach (var definition in upstream.Tools)
            {
                var name = $"{upstream.Name}.{definition.Name}";
                if (!IsToolName(name))
                    throw new MeepMcpConfigException($"The server \"{upstream.Name}\" has a tool \"{definition.Name}\", and \"{name}\" isn't a valid namespaced tool name.");
                if (!names.Add(name))
                    throw new MeepMcpConfigException($"The server \"{upstream.Name}\" has a tool \"{definition.Name}\", which collides with another server's tool as \"{name}\".");

                var annotations = definition.Definition.Annotations;
                tools.Add(McpServerTool.Create(
                    new GatewayToolFunction(name, definition),
                    new McpServerToolCreateOptions
                    {
                        Name = name,
                        Description = definition.Definition.Description,
                        Title = definition.Definition.Title,
                        ReadOnly = annotations?.ReadOnlyHint,
                        Destructive = annotations?.DestructiveHint,
                        Idempotent = annotations?.IdempotentHint,
                        OpenWorld = annotations?.OpenWorldHint,
                        UseStructuredContent = definition.Definition.OutputSchema is not null,
                        OutputSchema = definition.Definition.OutputSchema,
                        Meta = definition.Definition.Meta,
                        Icons = definition.Definition.Icons,
                    }));
            }
        }
        return tools;
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        foreach (var upstream in _upstreams)
            await upstream.DisposeAsync().ConfigureAwait(false);
    }

    private static bool IsToolName(string name) =>
        name.Length is >= 1 and <= 128 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');
}
