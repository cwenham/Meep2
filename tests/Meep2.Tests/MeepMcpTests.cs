using System.Text.Json;
using Meep2.Client;
using Meep2.Mcp;
using Meep2.Tests.Support;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Meep2.Tests;

/// <summary>The control-plane server's command line, tool selection and daemon tools.</summary>
public class MeepMcpTests
{
    private const string Ticker = """
        Interval 20ms
            WriteLine "{msg}" as Printer
        """;

    [Test]
    public async Task The_default_is_observe_only()
    {
        var options = MeepMcpOptions.Parse([]);

        await Assert.That(options.Allow).IsEqualTo(MeepMcpAllow.Observe);
        await Assert.That(options.Allows(MeepMcpAllow.Observe)).IsTrue();
        await Assert.That(options.Allows(MeepMcpAllow.Inject)).IsFalse();
        await Assert.That(options.Allows(MeepMcpAllow.Control)).IsFalse();
        await Assert.That(options.Allows(MeepMcpAllow.State)).IsFalse();
        await Assert.That(options.Allows(MeepMcpAllow.Content)).IsFalse();
    }

    [Test]
    public async Task Only_the_allowed_tools_are_advertised()
    {
        await Assert.That(Names(new MeepMcpOptions())).IsEquivalentTo(
            ["meep_status", "meep_pipelines", "meep_pipeline", "meep_graph", "meep_stats", "meep_source"]);

        var content = Names(new MeepMcpOptions { Allow = MeepMcpAllow.Observe | MeepMcpAllow.Content });
        await Assert.That(content).Contains("meep_tap");

        var all = Names(new MeepMcpOptions
        {
            Allow = MeepMcpAllow.Observe | MeepMcpAllow.Content | MeepMcpAllow.Inject | MeepMcpAllow.Control | MeepMcpAllow.State,
            Root = "/tmp",
        });
        await Assert.That(all).IsEquivalentTo(
        [
            "meep_status", "meep_pipelines", "meep_pipeline", "meep_graph", "meep_stats", "meep_source",
            "meep_tap", "meep_inject", "meep_start", "meep_stop", "meep_reload", "meep_state",
        ]);
    }

    [Test]
    public async Task Control_without_a_root_offers_no_start_and_says_why()
    {
        var options = new MeepMcpOptions { Allow = MeepMcpAllow.Observe | MeepMcpAllow.Control };

        // Q649, Q680: meep_start starts only files under a root, so without one it isn't offered at all.
        await Assert.That(Names(options)).DoesNotContain("meep_start");
        await Assert.That(Names(options)).Contains("meep_stop");
        await Assert.That(options.WhyNoStart).Contains("--root=FOLDER");
        await Assert.That((options with { Root = "/tmp" }).WhyNoStart).IsNull();
        await Assert.That(new MeepMcpOptions().WhyNoStart).IsNull();
    }

    [Test]
    public async Task The_command_line_reads_permissions_and_restrictions()
    {
        var options = MeepMcpOptions.Parse(["--allow", "observe,control", "--pipeline=newsletter", "--root", "/tmp"]);

        await Assert.That(options.Allows(MeepMcpAllow.Observe | MeepMcpAllow.Control)).IsTrue();
        await Assert.That(options.Allows(MeepMcpAllow.State)).IsFalse();
        await Assert.That(options.Pipeline).IsEqualTo("newsletter");
        await Assert.That(options.Root).IsEqualTo("/tmp");

        var unknown = await Assert.ThrowsAsync<ArgumentException>(() => Task.FromResult(MeepMcpOptions.Parse(["--allow=nope"])));
        await Assert.That(unknown!.Message).Contains("nope");
    }

    [Test]
    public async Task The_observing_tools_read_a_running_pipeline()
    {
        await using var lab = await DaemonLab.StartAsync(("ticker", Ticker));
        await lab.WaitFor("ticker", "running");
        var control = new MeepControl(lab.Client, new MeepMcpOptions());

        var status = await control.StatusAsync();
        using (var document = JsonDocument.Parse(status))
            await Assert.That(document.RootElement.GetProperty("version").GetString()).IsNotEmpty();

        var list = await control.PipelinesAsync();
        using (var document = JsonDocument.Parse(list))
            await Assert.That(document.RootElement[0].GetProperty("name").GetString()).IsEqualTo("ticker");

        var detail = await control.PipelineAsync("ticker");
        using (var document = JsonDocument.Parse(detail))
            await Assert.That(document.RootElement.GetProperty("name").GetString()).IsEqualTo("ticker");

        var graph = await control.GraphAsync("ticker");
        using (var document = JsonDocument.Parse(graph))
            await Assert.That(document.RootElement.GetProperty("modules").GetArrayLength()).IsGreaterThan(0);

        var stats = await control.StatsAsync("ticker");
        using (var document = JsonDocument.Parse(stats))
            await Assert.That(document.RootElement.GetProperty("modules").GetArrayLength()).IsGreaterThan(0);

        var source = await control.SourceAsync("ticker");
        using (var document = JsonDocument.Parse(source))
            await Assert.That(document.RootElement.GetProperty("text").GetString()).Contains("Interval 20ms");
    }

    [Test]
    public async Task A_tap_needs_content_and_returns_a_sample()
    {
        await using var lab = await DaemonLab.StartAsync(("ticker", Ticker));
        await lab.WaitFor("ticker", "running");
        var control = new MeepControl(lab.Client, new MeepMcpOptions { Allow = MeepMcpAllow.Observe | MeepMcpAllow.Content });

        var sample = await control.TapAsync("ticker", "Printer", limit: 1, seconds: 2);

        using var document = JsonDocument.Parse(sample);
        await Assert.That(document.RootElement.GetArrayLength()).IsEqualTo(1);
        await Assert.That(document.RootElement[0].GetProperty("message").GetProperty("type").GetString()).IsEqualTo("Tick");
    }

    [Test]
    public async Task Control_inject_state_and_stop_use_the_daemon()
    {
        await using var lab = await DaemonLab.StartAsync(("ticker", Ticker));
        await lab.WaitFor("ticker", "running");
        var control = new MeepControl(lab.Client, new MeepMcpOptions
        {
            Allow = MeepMcpAllow.Observe | MeepMcpAllow.Inject | MeepMcpAllow.Control | MeepMcpAllow.State,
        });

        var injected = await control.InjectAsync("ticker", "Printer", "hello");
        using (var document = JsonDocument.Parse(injected))
            await Assert.That(document.RootElement.GetProperty("module").GetString()).IsEqualTo("Printer");

        var state = await control.StateAsync("ticker");
        using (var document = JsonDocument.Parse(state))
            await Assert.That(document.RootElement.GetProperty("pipeline").GetString()).IsEqualTo("ticker");

        var reloaded = await control.ReloadAsync("ticker");
        using (var document = JsonDocument.Parse(reloaded))
            await Assert.That(document.RootElement.ValueKind).IsEqualTo(JsonValueKind.Object);

        var stopped = await control.StopAsync("ticker");
        await Assert.That(stopped).IsEqualTo("Stopped ticker.");
        await Wait.Until(() => lab.Client.ListAsync().GetAwaiter().GetResult().Count == 0);
    }

    [Test]
    public async Task A_pipeline_limit_hides_and_refuses_other_pipelines()
    {
        await using var lab = await DaemonLab.StartAsync(("one", Ticker), ("two", Ticker));
        await lab.WaitFor("one", "running");
        await lab.WaitFor("two", "running");
        var control = new MeepControl(lab.Client, new MeepMcpOptions { Pipeline = "one" });

        var list = await control.PipelinesAsync();
        using (var document = JsonDocument.Parse(list))
        {
            await Assert.That(document.RootElement.GetArrayLength()).IsEqualTo(1);
            await Assert.That(document.RootElement[0].GetProperty("name").GetString()).IsEqualTo("one");
        }

        var status = await control.StatusAsync();
        using (var document = JsonDocument.Parse(status))
            await Assert.That(document.RootElement.GetProperty("pipelines").GetArrayLength()).IsEqualTo(1);

        var refused = await Assert.ThrowsAsync<McpException>(() => control.PipelineAsync("two"));
        await Assert.That(refused!.Message).Contains("one");
    }

    [Test]
    public async Task A_root_restriction_refuses_a_file_outside_it()
    {
        await using var lab = await DaemonLab.StartAsync();
        var control = new MeepControl(lab.Client, new MeepMcpOptions
        {
            Allow = MeepMcpAllow.Control,
            Root = Path.Combine(lab.Home, "allowed"),
        });
        Directory.CreateDirectory(Path.Combine(lab.Home, "allowed"));

        var inside = lab.Write("allowed/ticker.meep", Ticker);
        var outside = lab.Write("outside.meep", Ticker);

        await Assert.That(async () => await control.StartAsync(Path.GetFileName(inside))).ThrowsNothing();
        await Assert.That(async () => await control.StartAsync(outside)).Throws<McpException>();
    }

    [Test]
    public async Task The_stdio_server_answers_an_mcp_client()
    {
        await using var lab = await DaemonLab.StartAsync(("ticker", Ticker));
        await lab.WaitFor("ticker", "running");

        var executable = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "meep-mcp.exe" : "meep-mcp");
        var environment = new Dictionary<string, string?> { ["MEEP_DAEMON"] = lab.Options.Socket };
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Command = executable,
            Arguments = ["--allow=observe"],
            EnvironmentVariables = environment,
        });
        await using var client = await McpClient.CreateAsync(transport);

        var tools = await client.ListToolsAsync();
        await Assert.That(tools.Select(tool => tool.Name)).Contains("meep_status");
        await Assert.That(tools.Select(tool => tool.Name)).DoesNotContain("meep_stop");

        var result = await client.CallToolAsync("meep_status");
        await Assert.That(result.IsError ?? false).IsFalse();
        var text = result.Content.OfType<TextContentBlock>().Single().Text!;
        using var document = JsonDocument.Parse(text);
        await Assert.That(document.RootElement.GetProperty("version").GetString()).IsNotEmpty();

        var detail = await client.CallToolAsync("meep_pipeline", new Dictionary<string, object?> { ["pipeline"] = "ticker" });
        await Assert.That(detail.IsError ?? false).IsFalse();
        await Assert.That(detail.Content.OfType<TextContentBlock>().Single().Text!).Contains("\"name\":\"ticker\"");
    }

    private static IReadOnlyList<string> Names(MeepMcpOptions options)
    {
        using var client = new DaemonClient(Path.Combine(Path.GetTempPath(), "meep-mcp-no-daemon.sock"));
        return [.. MeepMcpTools.Build(new MeepControl(client, options)).Select(tool => tool.ProtocolTool.Name)];
    }
}
