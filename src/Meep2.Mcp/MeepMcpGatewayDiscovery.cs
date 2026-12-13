using Meep2.Client;

namespace Meep2.Mcp;

/// <summary>Turns the daemon's MCP registry into the gateway's server list.</summary>
/// <remarks>
/// The daemon reports only running pipelines that named a service when they called <c>context.Listening</c>.
/// The gateway still connects and asks each endpoint for its tools; the registry saves it from being configured with
/// addresses, and carries a vault secret's name, never its value.
/// </remarks>
public static class MeepMcpGatewayDiscovery
{
    /// <summary>Asks the daemon for the pipeline servers it can see, and validates their names and addresses.</summary>
    /// <exception cref="MeepMcpConfigException">No pipeline serves MCP, or a discovered entry isn't usable.</exception>
    public static async Task<MeepMcpGatewayOptions> DiscoverAsync(DaemonClient client, CancellationToken cancellationToken = default)
    {
        var listens = await client.McpAsync(cancellationToken).ConfigureAwait(false);
        return FromListens(listens);
    }

    /// <summary>Turns the daemon's MCP entries into a validated server list, without connecting to the daemon.</summary>
    public static MeepMcpGatewayOptions FromListens(IReadOnlyList<ListenInfo> listens)
    {
        if (listens.Count == 0)
            throw new MeepMcpConfigException("The daemon knows of no running pipeline that serves MCP. Start one with Serve.MCP, or pass --servers=FILE.");

        var servers = new List<GatewayServer>(listens.Count);
        foreach (var listen in listens)
        {
            servers.Add(new GatewayServer
            {
                Name = NameOf(listen.Pipeline),
                Url = listen.Address,
                Token = listen.Token,
            });
        }
        return MeepMcpGatewayOptions.FromServers(servers, "the daemon's MCP registry");
    }

    /// <summary>
    /// A pipeline name as a tool namespace: letters, digits, hyphens and underscores, at most 64 characters. A name
    /// with anything else, such as a space, is folded to hyphens so the MCP tool name remains valid.
    /// </summary>
    public static string NameOf(string pipeline)
    {
        if (string.IsNullOrWhiteSpace(pipeline))
            throw new MeepMcpConfigException("The daemon listed an MCP server with no pipeline name.");
        var characters = pipeline.Trim().Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '-').ToArray();
        var name = new string(characters).Trim('-');
        if (name.Length == 0)
            throw new MeepMcpConfigException($"The pipeline \"{pipeline}\" can't be an MCP server name: it has no letters or digits.");
        return name.Length <= 64 ? name : name[..64];
    }
}
