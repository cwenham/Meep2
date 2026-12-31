using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;

namespace Meep2.Tests.Support;

/// <summary>A tiny MCP HTTP server that behaves like a pipeline's Serve.MCP, for gateway tests.</summary>
public sealed class FakeMcpServer : IAsyncDisposable
{
    private readonly TestServer _server;
    private readonly int _together;
    private readonly string? _listError;
    private readonly TaskCompletionSource _allHere = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Starts it.</summary>
    /// <param name="together">How many tool calls have to be waiting before any is answered, so that they overlap.</param>
    /// <param name="listError">Why it won't list its tools, or null if it will.</param>
    public FakeMcpServer(int together = 1, string? listError = null)
    {
        _together = together;
        _listError = listError;
        _server = new TestServer(HandleAsync);
    }

    /// <summary>The endpoint a gateway config should use.</summary>
    public string Url => _server.Url + "/mcp/";

    /// <summary>The last request's Authorization header, if it sent one.</summary>
    public string? LastAuthorization { get; private set; }

    /// <summary>Every request so far, in the order they came.</summary>
    public ConcurrentQueue<McpRequest> Requests { get; } = [];

    /// <summary>The tool calls so far.</summary>
    public IReadOnlyList<McpRequest> Calls => [.. Requests.Where(request => request.Method == "tools/call")];

    public ValueTask DisposeAsync() => _server.DisposeAsync();

    private async Task HandleAsync(HttpListenerContext context)
    {
        LastAuthorization = context.Request.Headers["Authorization"];
        using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
        var body = await reader.ReadToEndAsync();
        if (body.Length == 0)
        {
            await TestServer.Reply(context, 405, ""); // a GET for messages nobody asked for, which Serve.MCP doesn't offer either
            return;
        }
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        var method = root.GetProperty("method").GetString();
        JsonElement? id = root.TryGetProperty("id", out var idElement) ? idElement.Clone() : null;
        var room = root.TryGetProperty("params", out var parameters)
            && parameters.TryGetProperty("arguments", out var arguments)
            && arguments.TryGetProperty("room", out var roomValue)
            ? roomValue.GetString()
            : null;
        Requests.Enqueue(new McpRequest(method!, room, context.Request.Headers.AllKeys.ToDictionary(name => name!, name => context.Request.Headers[name]!, StringComparer.OrdinalIgnoreCase)));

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
            case "tools/list" when _listError is not null:
                await TestServer.Reply(context, 200, JsonSerializer.Serialize(new { jsonrpc = "2.0", id, error = new { code = -32000, message = _listError } }));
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
                if (Calls.Count >= _together)
                    _allHere.TrySetResult();
                await _allHere.Task;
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

/// <summary>What a <see cref="FakeMcpServer"/> was asked.</summary>
/// <param name="Method">The JSON-RPC method, such as <c>tools/call</c>.</param>
/// <param name="Room">The <c>room</c> argument, if it's a call with one.</param>
/// <param name="Headers">The request's HTTP headers.</param>
public sealed record McpRequest(string Method, string? Room, IReadOnlyDictionary<string, string> Headers);
