using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Meep2.Mcp;

/// <summary>The MCP server that aggregates pipeline servers, over stdio or Streamable HTTP.</summary>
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
        CallerPlace.Current = CallerPlace.ThisMachine; // it's what started this program
        await using var gateway = await MeepMcpGateway.ConnectAsync(options, token, cancellationToken).ConfigureAwait(false);
        await RunStdioAsync(gateway, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Connects the configured pipelines and serves the aggregated tools over Streamable HTTP.</summary>
    /// <param name="options">The connected pipelines, from a config file or the daemon.</param>
    /// <param name="token">Reads an upstream bearer token from the vault by name.</param>
    /// <param name="address">The loopback address to bind, such as <c>http://127.0.0.1:7300/mcp/</c>.</param>
    /// <param name="httpToken">The bearer token HTTP clients must present, already read from the vault.</param>
    /// <param name="cancellationToken">Stops the listener.</param>
    public static async Task RunHttpAsync(
        MeepMcpGatewayOptions options,
        Func<string, CancellationToken, ValueTask<string>> token,
        Uri address,
        string httpToken,
        CancellationToken cancellationToken = default)
    {
        await using var gateway = await MeepMcpGateway.ConnectAsync(options, token, cancellationToken).ConfigureAwait(false);
        await RunHttpAsync(gateway, address, httpToken, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Serves an already-connected gateway over Streamable HTTP, for the command and for tests.</summary>
    public static async Task RunHttpAsync(
        MeepMcpGateway gateway,
        Uri address,
        string httpToken,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        ArgumentNullException.ThrowIfNull(address);
        if (string.IsNullOrEmpty(httpToken))
            throw new MeepMcpConfigException("HTTP mode needs a bearer token.");

        var serverOptions = OptionsFor(gateway);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
        // HTTP has no protocol on stdout, but a tool's stdout should still be its own: Kestrel's request logs go nowhere.
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls(address.GetLeftPart(UriPartial.Authority));
        builder.Services
            .AddMcpServer(options =>
            {
                options.ServerInfo = serverOptions.ServerInfo;
                options.Capabilities = serverOptions.Capabilities;
                options.ServerInstructions = serverOptions.ServerInstructions;
                options.ToolCollection = serverOptions.ToolCollection;
            })
            .WithHttpTransport(options => options.Stateless = true);

        var app = builder.Build();
        var mcpPath = address.AbsolutePath.TrimEnd('/');
        if (mcpPath.Length == 0)
            mcpPath = "/";
        app.Use(async (context, next) =>
        {
            if (!context.Request.Path.StartsWithSegments(mcpPath, StringComparison.Ordinal))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            if (!string.Equals(context.Request.Host.Value, address.Authority, StringComparison.OrdinalIgnoreCase))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            if (!string.IsNullOrEmpty(context.Request.Headers.Origin))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            if (!Authorized(context.Request.Headers.Authorization, httpToken))
            {
                context.Response.Headers.WWWAuthenticate = "Bearer";
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
            CallerPlace.Current = CallerPlace.Of(context); // for this request only, and the tool calls in it
            await next().ConfigureAwait(false);
        });
        app.MapMcp(mcpPath);

        try
        {
            await app.StartAsync(cancellationToken).ConfigureAwait(false);
            await app.WaitForShutdownAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await app.StopAsync(CancellationToken.None).ConfigureAwait(false);
            await app.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The MCP server options for an already-connected gateway, for a transport other than stdio or a test. Pipelines take
    /// its clients to be on another machine unless <see cref="CallerPlace.Current"/> is set.
    /// </summary>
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

    private static async Task RunStdioAsync(MeepMcpGateway gateway, CancellationToken cancellationToken)
    {
        var serverOptions = OptionsFor(gateway);
        var transport = new StdioServerTransport(serverOptions, loggerFactory: null);
        await using var server = McpServer.Create(transport, serverOptions, loggerFactory: null, serviceProvider: null);
        await server.RunAsync(cancellationToken).ConfigureAwait(false);
    }

    private static bool Authorized(string? header, string token)
    {
        const string prefix = "Bearer ";
        if (header is null || !header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;
        var supplied = Encoding.UTF8.GetBytes(header[prefix.Length..].Trim());
        return CryptographicOperations.FixedTimeEquals(supplied, Encoding.UTF8.GetBytes(token));
    }

    private static string VersionOf() =>
        typeof(MeepMcpGatewayServer).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
}
