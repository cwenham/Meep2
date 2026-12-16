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
    /// <param name="client">The daemon, which must be on this machine: what it lists are loopback addresses there.</param>
    /// <param name="skipped">Told, in a sentence, of each entry left out because it isn't a loopback address.</param>
    /// <param name="cancellationToken">Cancels asking.</param>
    /// <exception cref="MeepMcpConfigException">The daemon is on another machine, or no usable pipeline serves MCP.</exception>
    public static async Task<MeepMcpGatewayOptions> DiscoverAsync(DaemonClient client, Action<string>? skipped = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        // Serve.MCP binds loopback on the daemon's machine, which isn't this one's loopback (Q679).
        if (client.Connection.IsRemote)
            throw new MeepMcpConfigException($"Discovery needs the daemon on this machine, and {client.Connection.Address} is another. Run the gateway there, or pass --servers=FILE with addresses this machine can reach.");
        var listens = await client.McpAsync(cancellationToken).ConfigureAwait(false);
        return FromListens(listens, skipped);
    }

    /// <summary>
    /// Turns the daemon's MCP entries into a validated server list, without connecting to the daemon. Only
    /// <c>http://</c> loopback addresses are kept, since that is all <c>Serve.MCP</c> binds: an entry that names
    /// anywhere else would have the gateway send its token there (Q679).
    /// </summary>
    /// <param name="listens">The daemon's entries.</param>
    /// <param name="skipped">Told, in a sentence, of each entry left out.</param>
    public static MeepMcpGatewayOptions FromListens(IReadOnlyList<ListenInfo> listens, Action<string>? skipped = null)
    {
        ArgumentNullException.ThrowIfNull(listens);
        var servers = new List<GatewayServer>(listens.Count);
        foreach (var listen in listens)
        {
            if (!Uri.TryCreate(listen.Address, UriKind.Absolute, out var address) || address.Scheme != Uri.UriSchemeHttp || !address.IsLoopback)
            {
                skipped?.Invoke($"Left out {listen.Pipeline}'s {listen.Label}: it says it serves MCP at {listen.Address}, which isn't an http:// address on this machine's loopback, as Serve.MCP's are.");
                continue;
            }
            servers.Add(new GatewayServer
            {
                Name = NameOf(listen.Pipeline),
                Url = listen.Address,
                Token = listen.Token,
            });
        }
        if (servers.Count == 0)
            throw new MeepMcpConfigException("The daemon knows of no running pipeline that serves MCP. Start one with Serve.MCP, or pass --servers=FILE.");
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
