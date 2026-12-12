using System.Text.Json;
using System.Text.Json.Serialization;
using Meep2.SDK.Secrets;
using Meep2.Shared;

namespace Meep2.Mcp;

/// <summary>One pipeline's MCP server, as the gateway's config names it.</summary>
public sealed record GatewayServer
{
    /// <summary>The short name used to namespace its tools, such as <c>home</c>.</summary>
    public string Name { get; init; } = "";

    /// <summary>The address of the pipeline's <c>Serve.MCP</c> endpoint.</summary>
    public string Url { get; init; } = "";

    /// <summary>The vault secret holding the bearer token, or null when the endpoint needs none.</summary>
    public string? Token { get; init; }

    /// <summary>The parsed endpoint, filled in when the config is validated.</summary>
    [JsonIgnore]
    public Uri? Endpoint { get; init; }
}

/// <summary>The gateway's server list, and the command line that points at it.</summary>
public sealed record MeepMcpGatewayOptions
{
    /// <summary>The pipelines to aggregate, in the order a person wrote them.</summary>
    public IReadOnlyList<GatewayServer> Servers { get; init; } = [];

    /// <summary>Reads and validates a gateway config file.</summary>
    /// <exception cref="MeepMcpConfigException">The file is missing, isn't valid JSON, or has a bad server entry.</exception>
    public static MeepMcpGatewayOptions Load(string path)
    {
        if (!File.Exists(path))
            throw new MeepMcpConfigException($"There's no gateway config at {path}. Write one with a \"servers\" list, or pass --servers=FILE.");
        MeepMcpGatewayOptions? options;
        try
        {
            options = JsonSerializer.Deserialize<MeepMcpGatewayOptions>(File.ReadAllText(path), Json);
        }
        catch (JsonException exception)
        {
            throw new MeepMcpConfigException($"The gateway config at {path} isn't valid JSON: {exception.Message}");
        }
        if (options is null)
            throw new MeepMcpConfigException($"The gateway config at {path} is empty.");
        return options.Validate(path);
    }

    /// <summary>The config's path, expanded and checked, from <c>--servers</c> or <c>MEEP_MCP_SERVERS</c>.</summary>
    public static string ParseServersPath(IReadOnlyList<string> args, string home)
    {
        string? path = null;
        for (var i = 0; i < args.Count; i++)
        {
            var (name, value) = Split(args, ref i);
            switch (name)
            {
                case "--servers":
                    if (string.IsNullOrWhiteSpace(value))
                        throw new MeepMcpConfigException("--servers needs a file path.");
                    path = value.Trim();
                    break;
                case "--http":
                    throw new MeepMcpConfigException("The gateway's HTTP mode isn't built yet; use stdio, which Claude Desktop and IDE clients launch.");
                default:
                    throw new MeepMcpConfigException($"Unknown option '{name}'. Try meep-mcp pipelines --help.");
            }
        }
        path ??= Environment.GetEnvironmentVariable("MEEP_MCP_SERVERS");
        if (string.IsNullOrWhiteSpace(path))
            throw new MeepMcpConfigException("The gateway needs a server list: pass --servers=FILE or set MEEP_MCP_SERVERS.");
        return Path.GetFullPath(HomeFolder.Expand(path));
    }

    /// <summary>The help a person sees when they run <c>meep-mcp pipelines --help</c>.</summary>
    public static string Usage => """
        meep-mcp pipelines — aggregate pipeline MCP servers into one.

        It connects to each pipeline's Serve.MCP endpoint, prefixes each tool with the server's name, and
        serves the result over stdio. The config names the endpoints and the vault secrets that hold their
        bearer tokens; it never holds a token value.

        Usage:
          meep-mcp pipelines --servers=FILE
          meep-mcp pipelines

        Options:
          --servers=FILE    The JSON server list. Default: MEEP_MCP_SERVERS.
          --help, -h        Show this help.

        The config looks like:
          {
            "servers": [
              { "name": "home", "url": "http://127.0.0.1:7301/mcp/", "token": "meep.mcp" },
              { "name": "newsletter", "url": "http://127.0.0.1:7302/mcp/", "token": "meep.mcp" }
            ]
          }

        A token names a vault secret, not a value. http:// is allowed only for a loopback endpoint; anything
        else must be https://. Stdout belongs to MCP: diagnostics go to stderr.
        """;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private MeepMcpGatewayOptions Validate(string path)
    {
        if (Servers is null || Servers.Count == 0)
            throw new MeepMcpConfigException($"The gateway config at {path} has no servers. Add at least one to \"servers\".");

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var validated = new List<GatewayServer>(Servers.Count);
        foreach (var server in Servers)
        {
            if (server is null)
                throw new MeepMcpConfigException($"The gateway config at {path} has a null server entry.");
            var name = server.Name?.Trim() ?? "";
            if (!IsName(name))
                throw new MeepMcpConfigException($"The gateway config at {path} has server name \"{server.Name}\"; names need 1–64 letters, digits, hyphens or underscores.");
            if (!names.Add(name))
                throw new MeepMcpConfigException($"The gateway config at {path} names two servers \"{name}\". Names are compared without case.");

            if (!Uri.TryCreate(server.Url, UriKind.Absolute, out var endpoint) || endpoint.Scheme is not ("http" or "https"))
                throw new MeepMcpConfigException($"The server \"{name}\" in {path} has no absolute http:// or https:// URL.");
            if (endpoint.UserInfo.Length > 0)
                throw new MeepMcpConfigException($"The server \"{name}\" in {path} puts credentials in its URL; use \"token\" for a vault secret instead.");
            if (endpoint.Scheme == "http" && !endpoint.IsLoopback)
                throw new MeepMcpConfigException($"The server \"{name}\" in {path} uses http:// for {endpoint.Host}; an endpoint off this machine must be https://.");

            var token = string.IsNullOrWhiteSpace(server.Token) ? null : server.Token.Trim();
            if (token is not null && !SecretName.TryParse(token, out _))
                throw new MeepMcpConfigException($"The server \"{name}\" in {path} has token \"{token}\"; that isn't a vault secret name.");

            validated.Add(server with { Name = name, Endpoint = endpoint, Token = token });
        }
        return this with { Servers = validated };
    }

    private static bool IsName(string name) =>
        name.Length is >= 1 and <= 64 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static (string Name, string Value) Split(IReadOnlyList<string> args, ref int index)
    {
        var arg = args[index];
        var equals = arg.IndexOf('=');
        if (equals > 0)
            return (arg[..equals], arg[(equals + 1)..]);
        if (arg == "--servers")
        {
            if (index + 1 >= args.Count)
                throw new MeepMcpConfigException("--servers needs a file path.");
            return (arg, args[++index]);
        }
        return (arg, "");
    }
}

/// <summary>Something in the gateway config or command line a person can fix.</summary>
public sealed class MeepMcpConfigException(string message) : Exception(message);
