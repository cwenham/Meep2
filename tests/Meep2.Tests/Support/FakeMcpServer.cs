using System.Net;
using System.Text;
using System.Text.Json;

namespace Meep2.Tests.Support;

/// <summary>A tiny MCP HTTP server that behaves like a pipeline's Serve.MCP, for gateway tests.</summary>
public sealed class FakeMcpServer : IAsyncDisposable
{
    private readonly TestServer _server;

    public FakeMcpServer()
    {
        _server = new TestServer(HandleAsync);
    }

    /// <summary>The endpoint a gateway config should use.</summary>
    public string Url => _server.Url + "/mcp/";

    /// <summary>The last request's Authorization header, if it sent one.</summary>
    public string? LastAuthorization { get; private set; }

    public ValueTask DisposeAsync() => _server.DisposeAsync();

    private async Task HandleAsync(HttpListenerContext context)
    {
        LastAuthorization = context.Request.Headers["Authorization"];
        using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
        var body = await reader.ReadToEndAsync();
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        var method = root.GetProperty("method").GetString();
        JsonElement? id = root.TryGetProperty("id", out var idElement) ? idElement.Clone() : null;

        switch (method)
        {
            case "initialize":
                await ReplyAsync(context, id, new
                {
                    protocolVersion = "2025-11-25",
                    capabilities = new { tools = new { } },
                    serverInfo = new { name = "fake-pipeline", version = "1.0.0" },
                });
                return;
            case "server/discover":
                await ReplyAsync(context, id, new Dictionary<string, object?>
                {
                    ["supportedVersions"] = new[] { "2026-07-28" },
                    ["capabilities"] = new { tools = new { } },
                    ["ttlMs"] = 0,
                    ["cacheScope"] = "private",
                    ["_meta"] = new Dictionary<string, object?>
                    {
                        ["io.modelcontextprotocol/serverInfo"] = new { name = "fake-pipeline", version = "1.0.0" },
                    },
                });
                return;
            case "notifications/initialized":
                await TestServer.Reply(context, 202, "");
                return;
            case "ping":
                await ReplyAsync(context, id, new { });
                return;
            case "tools/list":
                await ReplyAsync(context, id, new
                {
                    tools = new[]
                    {
                        new
                        {
                            name = "lights.on",
                            title = "Turn the lights on",
                            description = "Turns on one room's lights.",
                            inputSchema = new
                            {
                                type = "object",
                                properties = new { room = new { type = "string" } },
                                required = new[] { "room" },
                            },
                            annotations = new { readOnlyHint = false, destructiveHint = false },
                        },
                    },
                    ttlMs = 0,
                    cacheScope = "private",
                });
                return;
            case "tools/call":
                var parameters = root.GetProperty("params");
                var room = parameters.TryGetProperty("arguments", out var arguments)
                    && arguments.TryGetProperty("room", out var roomValue)
                    ? roomValue.GetString()
                    : null;
                await ReplyAsync(context, id, new
                {
                    content = new[] { new { type = "text", text = $"lit {room}" } },
                    isError = false,
                });
                return;
            default:
                await TestServer.Reply(context, 404, """{"message":"not found"}""");
                return;
        }
    }

    private static Task ReplyAsync(HttpListenerContext context, JsonElement? id, object result) =>
        TestServer.Reply(context, 200, JsonSerializer.Serialize(new { jsonrpc = "2.0", id, result }));
}
