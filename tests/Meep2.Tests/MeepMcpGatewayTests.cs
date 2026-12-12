using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using Meep2.Mcp;
using Meep2.Secrets;
using Meep2.SDK.Secrets;
using Meep2.Tests.Support;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Meep2.Tests;

/// <summary>The gateway's config, namespacing and local MCP server.</summary>
public class MeepMcpGatewayTests
{
    private const string Schema = """
        {
          "type": "object",
          "properties": { "room": { "type": "string" } },
          "required": ["room"]
        }
        """;

    [Test]
    public async Task The_gateway_config_names_servers_and_rejects_bad_ones()
    {
        using var folder = new TemporaryFolder();
        var path = folder.Write("gateway.json", """
            {
              "servers": [
                { "name": "home", "url": "http://127.0.0.1:7301/mcp/", "token": "meep.mcp" },
                { "name": "newsletter", "url": "https://example.test/mcp/" }
              ]
            }
            """);

        var options = MeepMcpGatewayOptions.Load(path);

        await Assert.That(options.Servers.Count).IsEqualTo(2);
        await Assert.That(options.Servers[0].Name).IsEqualTo("home");
        await Assert.That(options.Servers[0].Endpoint!.IsLoopback).IsTrue();
        await Assert.That(options.Servers[0].Token).IsEqualTo("meep.mcp");
        await Assert.That(options.Servers[1].Token).IsNull();

        var duplicate = folder.Write("duplicate.json", """
            { "servers": [
              { "name": "home", "url": "http://127.0.0.1:1/mcp/" },
              { "name": "HOME", "url": "http://127.0.0.1:2/mcp/" }
            ] }
            """);
        var duplicateError = await Assert.ThrowsAsync<MeepMcpConfigException>(() => Task.FromResult(MeepMcpGatewayOptions.Load(duplicate)));
        await Assert.That(duplicateError!.Message).Contains("two servers");

        var remoteHttp = folder.Write("remote.json", """{ "servers": [{ "name": "home", "url": "http://example.test/mcp/" }] }""");
        var httpError = await Assert.ThrowsAsync<MeepMcpConfigException>(() => Task.FromResult(MeepMcpGatewayOptions.Load(remoteHttp)));
        await Assert.That(httpError!.Message).Contains("https");

        var badToken = folder.Write("token.json", """{ "servers": [{ "name": "home", "url": "http://127.0.0.1:1/mcp/", "token": "not a name" }] }""");
        var tokenError = await Assert.ThrowsAsync<MeepMcpConfigException>(() => Task.FromResult(MeepMcpGatewayOptions.Load(badToken)));
        await Assert.That(tokenError!.Message).Contains("vault secret name");
    }

    [Test]
    public async Task The_gateway_command_line_finds_the_server_list()
    {
        using var folder = new TemporaryFolder();
        var path = folder.Write("gateway.json", """{ "servers": [{ "name": "home", "url": "http://127.0.0.1:1/mcp/" }] }""");

        var found = MeepMcpGatewayOptions.ParseServersPath(["--servers", path], folder.Path);
        await Assert.That(found).IsEqualTo(path);

        var missing = await Assert.ThrowsAsync<MeepMcpConfigException>(() => Task.FromResult(MeepMcpGatewayOptions.ParseServersPath([], folder.Path)));
        await Assert.That(missing!.Message).Contains("--servers");
    }

    [Test]
    public async Task The_gateway_namespaces_tools_and_calls_the_upstream()
    {
        var upstream = new FakeUpstream();
        await using var gateway = new MeepMcpGateway([upstream]);
        var names = gateway.BuildTools().Select(tool => tool.ProtocolTool.Name).ToList();
        await Assert.That(names).IsEquivalentTo(["home.lights.on"]);

        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var clientToServer = new Pipe();
        var serverToClient = new Pipe();
        var server = McpServer.Create(
            new StreamServerTransport(
                clientToServer.Reader.AsStream(),
                serverToClient.Writer.AsStream(),
                "gateway-test",
                loggerFactory: null),
            MeepMcpGatewayServer.OptionsFor(gateway),
            loggerFactory: null,
            serviceProvider: null);
        var running = server.RunAsync(cancellation.Token);
        await using var client = await McpClient.CreateAsync(
            new StreamClientTransport(
                clientToServer.Writer.AsStream(),
                serverToClient.Reader.AsStream(),
                loggerFactory: null));

        var tools = await client.ListToolsAsync(cancellationToken: cancellation.Token);
        await Assert.That(tools.Select(tool => tool.Name)).Contains("home.lights.on");
        var lights = tools.Single(tool => tool.Name == "home.lights.on");
        await Assert.That(lights.JsonSchema.GetProperty("properties").TryGetProperty("room", out _)).IsTrue();
        await Assert.That(lights.ProtocolTool.Annotations?.ReadOnlyHint ?? false).IsFalse();

        var result = await client.CallToolAsync(
            "home.lights.on",
            new Dictionary<string, object?> { ["room"] = "kitchen" },
            cancellationToken: cancellation.Token);
        await Assert.That(result.IsError ?? false).IsFalse();
        await Assert.That(result.Content.OfType<TextContentBlock>().Single().Text).IsEqualTo("lit kitchen");
        await Assert.That(upstream.Arguments!["room"]?.ToString()).IsEqualTo("kitchen");

        await client.DisposeAsync();
        cancellation.Cancel();
        try
        {
            await running;
        }
        catch (OperationCanceledException)
        {
            // The test's server stopped when its cancellation token fired.
        }
        await server.DisposeAsync();
    }

    [Test]
    public async Task The_gateway_connects_to_a_pipeline_endpoint_with_a_token()
    {
        await using var fake = new FakeMcpServer();
        var server = new GatewayServer
        {
            Name = "home",
            Url = fake.Url,
            Endpoint = new Uri(fake.Url),
            Token = "meep.mcp",
        };
        var options = new MeepMcpGatewayOptions { Servers = [server] };
        await using var gateway = await MeepMcpGateway.ConnectAsync(
            options,
            (name, _) =>
            {
                if (name != "meep.mcp")
                    throw new InvalidOperationException($"unexpected secret {name}");
                return ValueTask.FromResult("abc");
            });

        var definition = gateway.BuildTools().Single();
        await Assert.That(definition.ProtocolTool.Name).IsEqualTo("home.lights.on");
        await Assert.That(fake.LastAuthorization).IsEqualTo("Bearer abc");

        await using var upstream = await HttpMcpGatewayUpstream.ConnectAsync(server, "abc");
        var answer = await upstream.Tools[0].Call(
            new Dictionary<string, object?> { ["room"] = "hall" },
            CancellationToken.None);
        await Assert.That(answer.Content.OfType<TextContentBlock>().Single().Text).IsEqualTo("lit hall");
        await Assert.That(fake.LastAuthorization).IsEqualTo("Bearer abc");
    }

    [Test]
    public async Task The_gateway_refuses_two_servers_with_the_same_namespaced_tool()
    {
        await using var first = new FakeUpstream();
        await using var second = new FakeUpstream();
        await using var gateway = new MeepMcpGateway([first, second]);

        var error = await Assert.ThrowsAsync<MeepMcpConfigException>(() => Task.FromResult(gateway.BuildTools()));
        await Assert.That(error!.Message).Contains("collides");
    }

    [Test]
    public async Task The_gateway_reads_a_token_with_its_plugin_allowance()
    {
        using var folder = new TemporaryFolder();
        var vault = new SecretStoreOptions
        {
            Home = folder.Path,
            Wrapper = SecretWrapper.Passphrase,
            Passphrase = _ => ValueTask.FromResult("correct horse battery staple"),
            Iterations = 1_000,
        };
        await using (var store = await SecretStore.CreateAsync(vault))
        {
            await store.SetAsync(
                new SecretName("meep.mcp"),
                Encoding.UTF8.GetBytes("abc"),
                new SecretMetadata { Allow = ["plugin:meep-mcp"] });
        }

        await using var tokens = new GatewayTokenSource(vault);
        await Assert.That(await tokens.GetAsync("meep.mcp")).IsEqualTo("abc");
    }

    [Test]
    public async Task The_gateway_command_serves_namespaced_tools_over_stdio()
    {
        await using var fake = new FakeMcpServer();
        using var folder = new TemporaryFolder();
        var config = folder.Write("gateway.json", $$"""
            { "servers": [ { "name": "home", "url": "{{fake.Url}}" } ] }
            """);
        var executable = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "meep-mcp.exe" : "meep-mcp");
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Command = executable,
            Arguments = ["pipelines", "--servers=" + config],
        });
        await using var client = await McpClient.CreateAsync(transport);

        var tools = await client.ListToolsAsync();
        await Assert.That(tools.Select(tool => tool.Name)).Contains("home.lights.on");

        var result = await client.CallToolAsync(
            "home.lights.on",
            new Dictionary<string, object?> { ["room"] = "hall" });
        await Assert.That(result.IsError ?? false).IsFalse();
        await Assert.That(result.Content.OfType<TextContentBlock>().Single().Text).IsEqualTo("lit hall");
    }

    private sealed class FakeUpstream : IMcpGatewayUpstream
    {
        public FakeUpstream()
        {
            var definition = new Tool
            {
                Name = "lights.on",
                Description = "Turns on one room's lights.",
                InputSchema = JsonDocument.Parse(Schema).RootElement.Clone(),
                Annotations = new ToolAnnotations { ReadOnlyHint = false, DestructiveHint = false },
            };
            Tools = [new GatewayToolDefinition("lights.on", definition, CallAsync)];
        }

        public string Name => "home";

        public IReadOnlyList<GatewayToolDefinition> Tools { get; }

        public IReadOnlyDictionary<string, object?>? Arguments { get; private set; }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private ValueTask<CallToolResult> CallAsync(IReadOnlyDictionary<string, object?> arguments, CancellationToken cancellationToken)
        {
            Arguments = arguments;
            var room = arguments.TryGetValue("room", out var value) ? value?.ToString() : null;
            return ValueTask.FromResult(new CallToolResult
            {
                Content = [new TextContentBlock { Text = $"lit {room}" }],
            });
        }
    }
}
