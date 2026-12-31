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

    /// <summary>The gateway's server list, and the command that chooses between a file and the daemon.</summary>
    public sealed record MeepMcpGatewayOptions
    {
        /// <summary>The pipelines to aggregate, in the order a person wrote them, or as the daemon listed them.</summary>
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

        /// <summary>Validates servers from the daemon's registry, as a config file's list is validated.</summary>
        /// <exception cref="MeepMcpConfigException">A discovered server has an address, name or token the gateway can't use.</exception>
        public static MeepMcpGatewayOptions FromServers(IReadOnlyList<GatewayServer> servers, string source) =>
            new MeepMcpGatewayOptions { Servers = servers }.Validate(source);

        /// <summary>The config path from <c>--servers</c> or <c>MEEP_MCP_SERVERS</c>, or null to ask the daemon.</summary>
        public static string? ParseServersPath(IReadOnlyList<string> args, string home) =>
            MeepMcpGatewayCommand.Parse(args, home).ServersPath;

        /// <summary>The help a person sees when they run <c>meep-mcp pipelines --help</c>.</summary>
        public static string Usage => """
            meep-mcp pipelines — aggregate pipeline MCP servers into one.

            It connects to each pipeline's Serve.MCP endpoint, prefixes each tool with the server's name, and
            serves the result over stdio or HTTP. The daemon can discover running Serve.MCP endpoints; a static
            JSON file can name them instead. A config names the vault secrets that hold their bearer tokens; it
            never holds a token value.

            Usage:
              meep-mcp pipelines [--servers=FILE] [--http[=URL] --http-token=NAME]
              meep-mcp pipelines --help

            Options:
              --servers=FILE     The JSON server list. Without it, ask the daemon.
              --http[=URL]       Serve Streamable HTTP instead of stdio. Default: http://127.0.0.1:7300/mcp/
              --http-token=NAME  The vault secret HTTP clients must present as a bearer token; required with --http.
              --help, -h         Show this help.

            The config looks like:
              {
                "servers": [
                  { "name": "home", "url": "http://127.0.0.1:7301/mcp/", "token": "meep.mcp" },
                  { "name": "newsletter", "url": "http://127.0.0.1:7302/mcp/", "token": "meep.mcp" }
                ]
              }

            Without --servers, the daemon is found from MEEP_DAEMON, MEEP_CREDENTIAL, MEEP_IDENTITY,
            MEEP_CLIENT_CERTIFICATE, MEEP_CLIENT_KEY and MEEP_DAEMON_CA, or the local socket in $MEEP_HOME.
            A token names a vault secret, not a value. http:// is allowed only for a loopback endpoint; anything
            else must be https://. Stdout belongs to MCP: diagnostics go to stderr.

            With --http, a reverse proxy in front must add X-Forwarded-For and X-Forwarded-Proto. Without them, a
            pipeline takes a client on another machine to be on this one, and may answer it with more than it should.
            """;

        private static readonly JsonSerializerOptions Json = new()
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

        internal MeepMcpGatewayOptions Validate(string source)
        {
            if (Servers is null || Servers.Count == 0)
                throw new MeepMcpConfigException($"The gateway config at {source} has no servers. Add at least one to \"servers\".");

            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var validated = new List<GatewayServer>(Servers.Count);
            foreach (var server in Servers)
            {
                if (server is null)
                    throw new MeepMcpConfigException($"The gateway config at {source} has a null server entry.");
                var name = server.Name?.Trim() ?? "";
                if (!IsName(name))
                    throw new MeepMcpConfigException($"The gateway config at {source} has server name \"{server.Name}\"; names need 1–64 letters, digits, hyphens or underscores.");
                if (!names.Add(name))
                    throw new MeepMcpConfigException($"The gateway config at {source} names two servers \"{name}\". Names are compared without case.");

                if (!Uri.TryCreate(server.Url, UriKind.Absolute, out var endpoint) || endpoint.Scheme is not ("http" or "https"))
                    throw new MeepMcpConfigException($"The server \"{name}\" in {source} has no absolute http:// or https:// URL.");
                if (endpoint.UserInfo.Length > 0)
                    throw new MeepMcpConfigException($"The server \"{name}\" in {source} puts credentials in its URL; use \"token\" for a vault secret instead.");
                if (endpoint.Scheme == "http" && !endpoint.IsLoopback)
                    throw new MeepMcpConfigException($"The server \"{name}\" in {source} uses http:// for {endpoint.Host}; an endpoint off this machine must be https://.");

                var token = string.IsNullOrWhiteSpace(server.Token) ? null : server.Token.Trim();
                if (token is not null && !SecretName.TryParse(token, out _))
                    throw new MeepMcpConfigException($"The server \"{name}\" in {source} has token \"{token}\"; that isn't a vault secret name.");

                validated.Add(server with { Name = name, Endpoint = endpoint, Token = token });
            }
            return this with { Servers = validated };
        }

        private static bool IsName(string name) =>
            name.Length is >= 1 and <= 64 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

        internal static (string Name, string Value) Split(IReadOnlyList<string> args, ref int index)
        {
            var arg = args[index];
            var equals = arg.IndexOf('=');
            if (equals > 0)
                return (arg[..equals], arg[(equals + 1)..]);
            if (arg is "--servers" or "--http-token")
            {
                if (index + 1 >= args.Count)
                    throw new MeepMcpConfigException($"{arg} needs a value.");
                return (arg, args[++index]);
            }
            return (arg, "");
        }
    }

    /// <summary>The gateway's command line: a static file, or discovery, and an optional HTTP listener.</summary>
    public sealed record MeepMcpGatewayCommand
    {
        /// <summary>The config path, or null to discover from the daemon.</summary>
        public string? ServersPath { get; init; }

        /// <summary>The address to serve Streamable HTTP at, or null for stdio.</summary>
        public Uri? Http { get; init; }

        /// <summary>The vault secret HTTP clients must present, or null for stdio.</summary>
        public string? HttpToken { get; init; }

        /// <summary>Reads the gateway's options and validates the HTTP listener's token.</summary>
        /// <exception cref="MeepMcpConfigException">An option is missing, unknown, or invalid.</exception>
        public static MeepMcpGatewayCommand Parse(IReadOnlyList<string> args, string home)
        {
            string? serversPath = null;
            Uri? http = null;
            string? httpToken = null;
            for (var i = 0; i < args.Count; i++)
            {
                var (name, value) = MeepMcpGatewayOptions.Split(args, ref i);
                switch (name)
                {
                    case "--servers":
                        if (string.IsNullOrWhiteSpace(value))
                            throw new MeepMcpConfigException("--servers needs a file path.");
                        serversPath = value.Trim();
                        break;
                    case "--http":
                        http = ParseHttp(string.IsNullOrWhiteSpace(value) ? "http://127.0.0.1:7300/mcp/" : value);
                        break;
                    case "--http-token":
                        if (string.IsNullOrWhiteSpace(value))
                            throw new MeepMcpConfigException("--http-token needs a vault secret name.");
                        httpToken = value.Trim();
                        if (!SecretName.TryParse(httpToken, out _))
                            throw new MeepMcpConfigException($"--http-token names \"{httpToken}\", which isn't a vault secret name.");
                        break;
                    default:
                        throw new MeepMcpConfigException($"Unknown option '{name}'. Try meep-mcp pipelines --help.");
                }
            }

            if (http is null && httpToken is not null)
                throw new MeepMcpConfigException("--http-token needs --http.");
            if (http is not null && httpToken is null)
                throw new MeepMcpConfigException("--http needs --http-token=NAME: HTTP clients must present a vault secret.");
            serversPath ??= Environment.GetEnvironmentVariable("MEEP_MCP_SERVERS");
            return new MeepMcpGatewayCommand
            {
                ServersPath = string.IsNullOrWhiteSpace(serversPath) ? null : Path.GetFullPath(HomeFolder.Expand(serversPath)),
                Http = http,
                HttpToken = httpToken,
            };
        }

        private static Uri ParseHttp(string text)
        {
            if (!Uri.TryCreate(text, UriKind.Absolute, out var endpoint) || endpoint.Scheme != Uri.UriSchemeHttp)
                throw new MeepMcpConfigException("--http needs a loopback http:// URL, such as http://127.0.0.1:7300/mcp/.");
            if (!endpoint.IsLoopback)
                throw new MeepMcpConfigException($"--http can bind loopback only, not {endpoint.Host}. Put a TLS reverse proxy in front for a remote client.");
            if (endpoint.UserInfo.Length > 0 || endpoint.Query.Length > 0 || endpoint.Fragment.Length > 0)
                throw new MeepMcpConfigException("--http's URL can't have a user, query or fragment.");
            if (endpoint.Port is < 1 or > 65535)
                throw new MeepMcpConfigException("--http needs a port between 1 and 65535.");
            var path = endpoint.AbsolutePath;
            if (!path.EndsWith('/'))
                path += "/";
            return new UriBuilder(endpoint) { Path = path }.Uri;
        }
    }

/// <summary>Something in the gateway config or command line a person can fix.</summary>
public sealed class MeepMcpConfigException(string message) : Exception(message);
