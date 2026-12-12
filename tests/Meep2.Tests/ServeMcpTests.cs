using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Meep.Agents;
using Meep2.Meeplang.Loading;
using Meep2.Modules;
using Meep2.Runtime;
using Meep2.Secrets;
using Meep2.SDK.Messages;
using Meep2.SDK.Security;
using Meep2.SDK.Secrets;
using Meep2.Tests.Support;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Meep2.Tests;

/// <summary>The MCP server a pipeline can be, tested at its wire.</summary>
public class ServeMcpTests
{
    private const string Tools = """
        [
          {
            "name": "echo",
            "description": "Echo a room.",
            "inputSchema": {
              "type": "object",
              "properties": { "room": { "type": "string" } },
              "required": ["room"]
            }
          },
          {
            "name": "fail",
            "description": "Answer with an error.",
            "inputSchema": { "type": "object", "properties": {} }
          }
        ]
        """;

    private static string Pipeline(string url, string tools, string token = "") => $$"""
        Serve.MCP "{{url}}" tools="{{tools}}" timeout=750ms{{token}}
            Where msg.Name == "echo"
                Send text="hello {msg.room}"
            Where msg.Name == "fail"
                Send status=403 text="no"
        """;

    [Test]
    public async Task A_pipeline_answers_initialize_list_and_a_tool_call()
    {
        using var folder = new TemporaryFolder();
        var url = $"http://127.0.0.1:{TestServer.FreePort()}/mcp/";
        await using var running = await StartAsync(Pipeline(url, folder.Write("tools.json", Tools)), folder);

        var initialize = await RpcAsync(url, 1, "initialize", new { protocolVersion = "2026-07-28", capabilities = new { }, clientInfo = new { name = "test", version = "1" } });
        using (var document = JsonDocument.Parse(initialize))
        {
            var result = document.RootElement.GetProperty("result");
            await Assert.That(result.GetProperty("protocolVersion").GetString()).IsEqualTo("2026-07-28");
            await Assert.That(result.GetProperty("capabilities").TryGetProperty("tools", out _)).IsTrue();
            await Assert.That(result.GetProperty("serverInfo").GetProperty("name").GetString()).IsEqualTo("Meep");
        }

        var list = await RpcAsync(url, 2, "tools/list", new { });
        using (var document = JsonDocument.Parse(list))
        {
            var tools = document.RootElement.GetProperty("result").GetProperty("tools");
            await Assert.That(tools.GetArrayLength()).IsEqualTo(2);
            await Assert.That(tools[0].GetProperty("name").GetString()).IsEqualTo("echo");
            await Assert.That(tools[0].GetProperty("inputSchema").GetProperty("type").GetString()).IsEqualTo("object");
        }

        var call = await RpcAsync(url, 3, "tools/call", new { name = "echo", arguments = new { room = "kitchen" } });
        using (var document = JsonDocument.Parse(call))
        {
            var result = document.RootElement.GetProperty("result");
            await Assert.That(result.GetProperty("content")[0].GetProperty("type").GetString()).IsEqualTo("text");
            await Assert.That(result.GetProperty("content")[0].GetProperty("text").GetString()).IsEqualTo("hello kitchen");
            await Assert.That(result.GetProperty("isError").GetBoolean()).IsFalse();
        }

        var unknown = await PostAsync(url, """{"jsonrpc":"2.0","id":4,"method":"nope"}""");
        using (var document = JsonDocument.Parse(unknown.Body))
        {
            await Assert.That(unknown.Status).IsEqualTo(HttpStatusCode.OK);
            await Assert.That(document.RootElement.GetProperty("error").GetProperty("code").GetInt32()).IsEqualTo(-32601);
        }
    }

    [Test]
    public async Task Inline_json_tools_need_no_file()
    {
        using var folder = new TemporaryFolder();
        var url = $"http://127.0.0.1:{TestServer.FreePort()}/mcp/";
        await using var running = await StartAsync($$"""Serve.MCP "{{url}}" tools="json:[]" timeout=750ms""", folder);

        var list = await RpcAsync(url, 1, "tools/list", new { });
        using var document = JsonDocument.Parse(list);
        await Assert.That(document.RootElement.GetProperty("result").GetProperty("tools").GetArrayLength()).IsEqualTo(0);
    }

    [Test]
    public async Task The_official_mcp_client_can_list_and_call_a_pipeline_tool()
    {
        using var folder = new TemporaryFolder();
        var url = $"http://127.0.0.1:{TestServer.FreePort()}/mcp/";
        await using var running = await StartAsync(Pipeline(url, folder.Write("tools.json", Tools)), folder);

        var options = new HttpClientTransportOptions
        {
            Endpoint = new Uri(url),
            TransportMode = HttpTransportMode.StreamableHttp,
            EnableStandaloneGetStream = false,
        };
        await using var transport = new HttpClientTransport(options);
        await using var client = await McpClient.CreateAsync(transport);

        var tools = await client.ListToolsAsync();
        await Assert.That(tools.Select(tool => tool.Name)).Contains("echo");

        var result = await client.CallToolAsync("echo", new Dictionary<string, object?> { ["room"] = "lounge" });
        await Assert.That(result.IsError).IsFalse();
        await Assert.That(result.Content.OfType<TextContentBlock>().Single().Text).IsEqualTo("hello lounge");
    }

    [Test]
    public async Task A_status_of_400_or_more_becomes_an_mcp_tool_error()
    {
        using var folder = new TemporaryFolder();
        var url = $"http://127.0.0.1:{TestServer.FreePort()}/mcp/";
        await using var running = await StartAsync(Pipeline(url, folder.Write("tools.json", Tools)), folder);

        var call = await RpcAsync(url, 1, "tools/call", new { name = "fail", arguments = new { } });
        using var document = JsonDocument.Parse(call);
        var result = document.RootElement.GetProperty("result");
        await Assert.That(result.GetProperty("isError").GetBoolean()).IsTrue();
        await Assert.That(result.GetProperty("content")[0].GetProperty("text").GetString()).IsEqualTo("no");
    }

    [Test]
    public async Task A_call_nothing_answers_becomes_a_json_rpc_error()
    {
        using var folder = new TemporaryFolder();
        var url = $"http://127.0.0.1:{TestServer.FreePort()}/mcp/";
        await using var running = await StartAsync(Pipeline(url, folder.Write("tools.json", Tools)), folder);

        var call = await RpcAsync(url, 1, "tools/call", new { name = "missing", arguments = new { } });
        using var document = JsonDocument.Parse(call);
        await Assert.That(document.RootElement.GetProperty("error").GetProperty("code").GetInt32()).IsEqualTo(-32000);
        await Assert.That(document.RootElement.GetProperty("error").GetProperty("message").GetString()).Contains("didn't answer");
    }

    [Test]
    public async Task A_browser_origin_is_refused()
    {
        using var folder = new TemporaryFolder();
        var url = $"http://127.0.0.1:{TestServer.FreePort()}/mcp/";
        await using var running = await StartAsync(Pipeline(url, folder.Write("tools.json", Tools)), folder);

        var answer = await PostAsync(url, """{"jsonrpc":"2.0","id":1,"method":"ping"}""", origin: "http://evil.example");
        await Assert.That(answer.Status).IsEqualTo(HttpStatusCode.Forbidden);
    }

    [Test]
    public async Task A_token_from_the_vault_is_required_when_it_is_named()
    {
        using var folder = new TemporaryFolder();
        var secretOptions = new SecretStoreOptions
        {
            Home = folder.Path,
            Wrapper = SecretWrapper.Passphrase,
            Passphrase = _ => ValueTask.FromResult("correct horse battery staple"),
            Iterations = 1_000,
        };
        await using var store = await SecretStore.CreateAsync(secretOptions);
        await store.SetAsync(new SecretName("mcp"), Encoding.UTF8.GetBytes("tok"), new SecretMetadata { Allow = ["pipeline:serve"] });
        await using var provider = new SecretStoreProvider(secretOptions);

        var url = $"http://127.0.0.1:{TestServer.FreePort()}/mcp/";
        await using var running = await StartAsync(Pipeline(url, folder.Write("tools.json", Tools), " token=\"mcp\""), folder, provider.For);

        var refused = await PostAsync(url, """{"jsonrpc":"2.0","id":1,"method":"ping"}""");
        await Assert.That(refused.Status).IsEqualTo(HttpStatusCode.Unauthorized);

        var accepted = await PostAsync(url, """{"jsonrpc":"2.0","id":1,"method":"ping"}""", token: "tok");
        await Assert.That(accepted.Status).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(accepted.Body).Contains("\"result\":{}");
    }

    private static async Task<Running> StartAsync(string text, TemporaryFolder folder, Func<string, string?, ISecretStore>? secrets = null)
    {
        var registry = new ModuleRegistry()
            .AddAssembly(CoreModules.Assembly)
            .AddPlugin("Agents", typeof(ServeMcp).Assembly);
        var errors = new ConcurrentQueue<string>();
        var options = new PipelineOptions
        {
            Credential = PipelineCredential.Owner("a test built it"),
            UnhandledError = error => errors.Enqueue(error.Error),
        };
        if (secrets is not null)
            options = options with { SecretStore = secrets };
        var result = new PipelineLoader(registry).Load(Script.Parse(text, "serve.meep"), options);
        if (result.Pipeline is null)
            throw new InvalidOperationException(string.Join("\n", result.Diagnostics));
        var running = new Running(result.Pipeline, errors);
        await running.WaitUntilUpAsync();
        return running;
    }

    private static async Task<string> RpcAsync(string url, int id, string method, object parameters)
    {
        var body = JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters });
        var answer = await PostAsync(url, body);
        await Assert.That(answer.Status).IsEqualTo(HttpStatusCode.OK);
        return answer.Body;
    }

    private static async Task<(HttpStatusCode Status, string Body)> PostAsync(string url, string body, string? token = null, string? origin = null)
    {
        using var client = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        if (token is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (origin is not null)
            request.Headers.Add("Origin", origin);
        using var response = await client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private sealed class Running(Pipeline pipeline, ConcurrentQueue<string> errors) : IAsyncDisposable
    {
        private readonly Task _running = pipeline.RunAsync();

        public async Task WaitUntilUpAsync()
        {
            string? url = null;
            for (var attempt = 0; attempt < 100; attempt++)
            {
                if (_running.IsCompleted)
                    throw new InvalidOperationException($"The pipeline stopped before serving: {string.Join(" | ", errors)}", _running.Exception);
                url = pipeline.GetListening().FirstOrDefault().Address;
                if (url is null)
                {
                    await Task.Delay(50);
                    continue;
                }
                try
                {
                    using var client = new HttpClient();
                    using var response = await client.PostAsync(url, new StringContent("""{"jsonrpc":"2.0","id":1,"method":"ping"}""", Encoding.UTF8, "application/json"));
                    if (response.StatusCode is HttpStatusCode.OK or HttpStatusCode.Unauthorized)
                        return;
                }
                catch (HttpRequestException)
                {
                    // Not listening yet.
                }
                await Task.Delay(50);
            }
            throw new InvalidOperationException($"The pipeline didn't start listening at {url ?? "(nothing)"}: {string.Join(" | ", errors)}");
        }

        public async ValueTask DisposeAsync()
        {
            pipeline.Stop();
            await Wait.For(_running);
            await pipeline.DisposeAsync();
        }
    }
}
