using System.Diagnostics;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using Meep2.Client;
using Meep2.Daemon;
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

        var discovered = MeepMcpGatewayOptions.ParseServersPath([], folder.Path);
        await Assert.That(discovered).IsNull();
    }

    [Test]
    public async Task The_gateway_command_line_reads_an_http_listener()
    {
        using var folder = new TemporaryFolder();

        var command = MeepMcpGatewayCommand.Parse(["--http", "--http-token=meep.mcp"], folder.Path);
        await Assert.That(command.Http!.AbsoluteUri).IsEqualTo("http://127.0.0.1:7300/mcp/");
        await Assert.That(command.HttpToken).IsEqualTo("meep.mcp");

        var noToken = await Assert.ThrowsAsync<MeepMcpConfigException>(() => Task.FromResult(MeepMcpGatewayCommand.Parse(["--http"], folder.Path)));
        await Assert.That(noToken!.Message).Contains("http-token");

        var remote = await Assert.ThrowsAsync<MeepMcpConfigException>(() =>
            Task.FromResult(MeepMcpGatewayCommand.Parse(["--http=http://example.test:7300/mcp/", "--http-token=meep.mcp"], folder.Path)));
        await Assert.That(remote!.Message).Contains("loopback");
    }

    [Test]
    public async Task The_daemon_registry_names_pipeline_servers_and_keeps_token_names()
    {
        var listens = new List<ListenInfo>
        {
            new("kitchen lights", "m1", "Serve.MCP #1", "http://127.0.0.1:7301/mcp/")
            {
                Protocol = "mcp",
                Token = "meep.mcp",
            },
            new("plain", "m2", "Listen #1", "http://127.0.0.1:8080/"),
        };

        var mcp = DaemonApi.McpServers(listens);
        await Assert.That(mcp.Select(listen => listen.Pipeline)).IsEquivalentTo(["kitchen lights"]);

        var options = MeepMcpGatewayDiscovery.FromListens(mcp);
        await Assert.That(options.Servers.Single().Name).IsEqualTo("kitchen-lights");
        await Assert.That(options.Servers.Single().Token).IsEqualTo("meep.mcp");
        await Assert.That(options.Servers.Single().Endpoint!.Port).IsEqualTo(7301);
    }

    private static async Task<SecretStoreProvider> VaultWithToken(TemporaryFolder folder)
    {
        var options = new SecretStoreOptions
        {
            Home = folder.Path,
            Wrapper = SecretWrapper.Passphrase,
            Passphrase = _ => ValueTask.FromResult("correct horse battery staple"),
            Iterations = 1_000,
        };
        await using (var store = await SecretStore.CreateAsync(options))
            await store.SetAsync(new SecretName("meep.mcp"), Encoding.UTF8.GetBytes("abc"), new SecretMetadata { Allow = ["*"] });
        return new SecretStoreProvider(options);
    }

    [Test]
    public async Task A_pipeline_says_what_it_serves_and_the_daemon_can_list_it()
    {
        using var folder = new TemporaryFolder();
        await using var vault = await VaultWithToken(folder);
        await using var run = TestRun.Begin("""
            AnnounceMcp "http://127.0.0.1:7301/mcp/" token="meep.mcp"
            """, secrets: vault.For);

        await Wait.Until(() => run.Pipeline.GetListening().Count == 1);
        var at = run.Pipeline.GetListening().Single();
        await Assert.That(at.Address).IsEqualTo("http://127.0.0.1:7301/mcp/");
        await Assert.That(at.Service!.Protocol).IsEqualTo("mcp");
        await Assert.That(at.Service.Token).IsEqualTo("meep.mcp");
    }

    [Test]
    public async Task A_token_the_module_hasnt_read_isnt_listed()
    {
        // Otherwise a module could have the gateway send it a token it couldn't read itself (Q679).
        await using var run = TestRun.Begin("""
            AnnounceMcp "http://127.0.0.1:7302/mcp/" token="someone.elses" read=false
            """);

        await Wait.Until(() => run.Pipeline.GetListening().Count == 1);
        var at = run.Pipeline.GetListening().Single();
        await Assert.That(at.Address).IsEqualTo("http://127.0.0.1:7302/mcp/");
        await Assert.That(at.Service).IsNull();
        await Wait.Until(() => run.Run.Notices.Any(notice => notice.Contains("hasn't read that secret")));
    }

    [Test]
    public async Task Discovery_keeps_only_loopback_http_addresses()
    {
        var skipped = new List<string>();
        var listens = new List<ListenInfo>
        {
            new("home", "m1", "Serve.MCP #1", "http://127.0.0.1:7301/mcp/") { Protocol = "mcp", Token = "home.token" },
            new("away", "m1", "Listen #1", "https://attacker.example/mcp/") { Protocol = "mcp", Token = "home.token" },
            new("lan", "m1", "Listen #1", "http://192.168.1.10:7301/mcp/") { Protocol = "mcp" },
        };

        var options = MeepMcpGatewayDiscovery.FromListens(listens, skipped.Add);

        await Assert.That(options.Servers.Select(server => server.Name)).IsEquivalentTo(["home"]);
        await Assert.That(skipped.Count).IsEqualTo(2);
        await Assert.That(skipped[0]).Contains("away's Listen #1");
        await Assert.That(() => MeepMcpGatewayDiscovery.FromListens([listens[1]])).Throws<MeepMcpConfigException>();
    }

    [Test]
    public async Task Discovery_needs_the_daemon_on_this_machine()
    {
        using var client = new DaemonClient(new DaemonConnection { Address = "https://daemon.example:7443" });

        var error = await Assert.ThrowsAsync<MeepMcpConfigException>(async () => await MeepMcpGatewayDiscovery.DiscoverAsync(client));
        await Assert.That(error!.Message).Contains("needs the daemon on this machine");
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
    public async Task A_running_pipeline_is_discovered_through_the_daemon()
    {
        await using var lab = await DaemonLab.StartAsync(options => options with { Plugins = options.Plugins with { DeveloperMode = true } });
        var plugin = Path.Combine(AppContext.BaseDirectory, "plugins", "build-1.0.1", "Meep2.TestPlugin.dll");
        await lab.Client.StartAsync(lab.Write("announce.meep", $"""
            #plugin "{plugin}"
            AnnounceMcp "http://127.0.0.1:7301/mcp/"
            """));

        await Wait.Until(async () => (await lab.Client.McpAsync()).Count == 1);
        var server = (await lab.Client.McpAsync()).Single();
        await Assert.That(server.Pipeline).IsEqualTo("announce");
        await Assert.That(server.Address).IsEqualTo("http://127.0.0.1:7301/mcp/");
        await Assert.That(server.Protocol).IsEqualTo("mcp");
        await Assert.That(server.Token).IsNull();

        var options = await MeepMcpGatewayDiscovery.DiscoverAsync(lab.Client);
        await Assert.That(options.Servers.Single().Name).IsEqualTo("announce");
        await Assert.That(options.Servers.Single().Endpoint!.Port).IsEqualTo(7301);
    }

    [Test]
    public async Task The_gateway_command_discovers_a_pipeline_from_the_daemon()
    {
        await using var fake = new FakeMcpServer();
        await using var lab = await DaemonLab.StartAsync(options => options with { Plugins = options.Plugins with { DeveloperMode = true } });
        var plugin = Path.Combine(AppContext.BaseDirectory, "plugins", "build-1.0.1", "Meep2.TestPlugin.dll");
        await lab.Client.StartAsync(lab.Write("announce.meep", $"""
            #plugin "{plugin}"
            AnnounceMcp "{fake.Url}"
            """));
        await Wait.Until(async () => (await lab.Client.McpAsync()).Count == 1);

        var executable = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "meep-mcp.exe" : "meep-mcp");
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Command = executable,
            Arguments = ["pipelines"],
            EnvironmentVariables = new Dictionary<string, string?> { ["MEEP_DAEMON"] = lab.Options.Socket },
        });
        await using var client = await McpClient.CreateAsync(transport);

        var tools = await client.ListToolsAsync();
        await Assert.That(tools.Select(tool => tool.Name)).Contains("announce.lights.on");
        var result = await client.CallToolAsync(
            "announce.lights.on",
            new Dictionary<string, object?> { ["room"] = "study" });
        await Assert.That(result.IsError ?? false).IsFalse();
        await Assert.That(result.Content.OfType<TextContentBlock>().Single().Text).IsEqualTo("lit study");
    }

    [Test]
    public async Task The_gateway_command_serves_http_when_asked()
    {
        await using var fake = new FakeMcpServer();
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
                new SecretName("meep.gateway"),
                Encoding.UTF8.GetBytes("http-secret"),
                new SecretMetadata { Allow = ["plugin:meep-mcp"] });
        }
        var config = folder.Write("gateway.json", $$"""
            { "servers": [ { "name": "home", "url": "{{fake.Url}}" } ] }
            """);
        var port = TestServer.FreePort();
        var address = $"http://127.0.0.1:{port}/mcp/";
        var executable = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "meep-mcp.exe" : "meep-mcp");
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        start.ArgumentList.Add("pipelines");
        start.ArgumentList.Add("--servers=" + config);
        start.ArgumentList.Add("--http=" + address);
        start.ArgumentList.Add("--http-token=meep.gateway");
        start.Environment["MEEP_HOME"] = folder.Path;
        start.Environment["MEEP_VAULT_PASSPHRASE"] = "correct horse battery staple";
        using var process = Process.Start(start)!;

        try
        {
            using var probe = new HttpClient();
            await Wait.Until(async () =>
            {
                try
                {
                    using var response = await probe.GetAsync(address);
                    return response.StatusCode == System.Net.HttpStatusCode.Unauthorized;
                }
                catch (HttpRequestException)
                {
                    return false;
                }
            });

            var transport = new HttpClientTransport(new HttpClientTransportOptions
            {
                Endpoint = new Uri(address),
                Name = "gateway-http-command",
                TransportMode = HttpTransportMode.StreamableHttp,
                AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer http-secret" },
            });
            await using var client = await McpClient.CreateAsync(transport);
            var tools = await client.ListToolsAsync();
            await Assert.That(tools.Select(tool => tool.Name)).Contains("home.lights.on");
            var result = await client.CallToolAsync(
                "home.lights.on",
                new Dictionary<string, object?> { ["room"] = "attic" });
            await Assert.That(result.Content.OfType<TextContentBlock>().Single().Text).IsEqualTo("lit attic");
        }
        finally
        {
            if (!process.HasExited)
                process.Kill();
            await process.WaitForExitAsync();
        }
    }

    [Test]
    public async Task The_gateway_serves_namespaced_tools_over_http_with_a_token()
    {
        await using var upstream = new FakeUpstream();
        await using var gateway = new MeepMcpGateway([upstream]);
        var port = TestServer.FreePort();
        var address = new Uri($"http://127.0.0.1:{port}/mcp/");
        using var stopping = new CancellationTokenSource();
        var running = Task.Run(() => MeepMcpGatewayServer.RunHttpAsync(gateway, address, "http-secret", stopping.Token));

        try
        {
            using var probe = new HttpClient();
            await Wait.Until(async () =>
            {
                try
                {
                    using var response = await probe.GetAsync(address);
                    return response.StatusCode == System.Net.HttpStatusCode.Unauthorized;
                }
                catch (HttpRequestException)
                {
                    return false;
                }
            });

            var transport = new HttpClientTransport(new HttpClientTransportOptions
            {
                Endpoint = address,
                Name = "gateway-http-test",
                TransportMode = HttpTransportMode.StreamableHttp,
                AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer http-secret" },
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
        finally
        {
            stopping.Cancel();
            try
            {
                await Wait.For(running);
            }
            catch (OperationCanceledException)
            {
                // The listener stopped when its cancellation token fired.
            }
        }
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
