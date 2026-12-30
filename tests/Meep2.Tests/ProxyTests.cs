using System.Diagnostics;
using System.Net;
using Meep2.Client;
using Meep2.Mcp;
using Meep2.Meeplang.Syntax;
using Meep2.Modules;
using Meep2.Plugins;
using Meep2.SDK.Messages;
using Meep2.SDK.Security;
using Meep2.Shared;
using Meep2.Tests.Support;

namespace Meep2.Tests;

/// <summary>
/// What's sent to this machine never goes through an HTTP proxy, which may be on another (sensitivity.md, Q992), nor does
/// a request that may reach only public or only private addresses (Q994). Each test also asks for something elsewhere,
/// which does go through it, so one that's no longer in use fails the test.
/// The proxy is the whole process's, so none of these can run beside another test.
/// </summary>
[NotInParallel]
public class ProxyTests
{
    private const string Secret = "swordfish";

    [Test]
    [Arguments("http://localhost:8080/")]
    [Arguments("http://LOCALHOST./")]
    [Arguments("ws://notes.localhost/")]
    [Arguments("http://127.8.0.1/")]
    [Arguments("https://[::1]:8080/")]
    [Arguments("http://localhost.example.com/")]
    [Arguments("http://192.168.0.2/")]
    [Arguments("http://loopback/")]
    [Arguments("wss://example.com/in")]
    [Arguments("https://direct.example.com/")]
    public async Task The_proxy_is_for_every_address_but_what_counts_as_this_machine(string address)
    {
        var usual = new WebProxy("http://proxy.example.com:3128", BypassOnLocal: false, BypassList: ["direct"]) { Credentials = new NetworkCredential("me", "pass") };
        var proxy = new ProxyToOthers(usual);
        var uri = new Uri(address);
        var here = Exit.To(uri).Kind == ExitKind.ThisMachine;

        await Assert.That(proxy.IsBypassed(uri)).IsEqualTo(here || address.Contains("direct", StringComparison.Ordinal));
        await Assert.That(proxy.GetProxy(uri)).IsEqualTo(here ? null : usual.GetProxy(uri));
        await Assert.That(proxy.Credentials).IsSameReferenceAs(usual.Credentials);
    }

    [Test]
    public async Task Send_and_Fetch_reach_this_machine_without_the_proxy()
    {
        using var proxy = new ProxyForEverything();
        using var server = new RecordingServer("in person").Start();

        var run = await TestRun.Start($$"""
            Prose "{{Secret}}" @sensitivity=compromising
                Send "http://127.0.0.1:{{server.Port}}/in"
                    Sink as Sent @no-errors
                Fetch "http://localhost:{{server.Port}}/{msg.Text}"
                    Sink as Fetched @no-errors
                Fetch "http://{{ProxyForEverything.Elsewhere}}/feed"
                    Sink as Away @no-errors
            """);

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(proxy.Strays).IsEmpty();
        await Assert.That(server.Requests).IsEquivalentTo(["POST /in", $"GET /{Secret}"]);
        await Assert.That(server.Bodies).IsEquivalentTo([Secret]);
        await Assert.That(run.At("Fetched").Single().ToText()).IsEqualTo("in person");
        await Assert.That(run.At("Away").Single().ToText()).IsEqualTo("by proxy");
    }

    [Test]
    public async Task A_redirect_to_this_machine_is_followed_without_the_proxy()
    {
        using var server = new RecordingServer("in person").Start();
        using var proxy = new ProxyForEverything(new Dictionary<string, string>
        {
            [$"http://{ProxyForEverything.Elsewhere}/away"] = $"http://localhost:{server.Port}/home",
        });

        var run = await TestRun.Start($"""
            Numbers to=1
                Fetch "http://{ProxyForEverything.Elsewhere}/away"
                    Sink as Fetched
            """);

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(proxy.Requests).IsEquivalentTo([$"GET http://{ProxyForEverything.Elsewhere}/away"]);
        await Assert.That(run.At("Fetched").Single().ToText()).IsEqualTo("in person");
    }

    [Test]
    public async Task A_websocket_to_this_machine_is_opened_without_the_proxy()
    {
        using var proxy = new ProxyForEverything();
        var port = TestServer.FreePort();
        await using var server = TestRun.Begin($"""
            Listen "ws://127.0.0.1:{port}/in/"
                Sink
            """);
        await server.Quiet();
        await using var client = TestRun.Begin($"""
            Prose "{Secret}" @sensitivity=compromising
                Send "ws://127.0.0.1:{port}/in/"
                Send "ws://{ProxyForEverything.Elsewhere}/in/" text="hello" tries=1
            """);

        await Wait.Until(() => proxy.Requests.Contains($"CONNECT {ProxyForEverything.Elsewhere}:80"));
        await Wait.Until(() => proxy.Strays.Count > 0 || server.Run.At("Sink").OfType<IHasText>().Any(m => m.Text == Secret));

        await Assert.That(proxy.Strays).IsEmpty();
    }

    [Test]
    public async Task A_script_fetches_from_this_machine_without_the_proxy()
    {
        using var proxy = new ProxyForEverything();
        using var server = new RecordingServer("in person").Start();

        var run = await TestRun.Start($"""
            script Home lua holds="meep.network.send"
                local body = meep.fetch("http://localhost:{server.Port}/hi")
                return body
            script Away lua holds="meep.network.send"
                local body = meep.fetch("http://{ProxyForEverything.Elsewhere}/hi")
                return body
            Numbers to=1
                Calc Home
                    Sink as Here
                Calc Away
                    Sink as There
            """);

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(proxy.Strays).IsEmpty();
        await Assert.That(run.At("Here").Single().ToText()).IsEqualTo("in person");
        await Assert.That(run.At("There").Single().ToText()).IsEqualTo("by proxy");
    }

    // The proxy is at a private address, so asking it would let :private out to anywhere, and refuse everything to :public.
    // Port 80 is allowed by name, so a request there goes through the proxy; the rest are only for the kind of address.
    [Test]
    [Arguments("private")]
    [Arguments("public")]
    public async Task A_request_held_to_one_kind_of_address_connects_to_it_without_the_proxy(string kind)
    {
        using var proxy = new ProxyForEverything();
        const string Host = ProxyForEverything.Elsewhere;

        var run = await TestRun.Start($"""
            #holds meep.scripts.run meep.network.send:{kind} meep.network.send:{Host}:80
            script Get lua holds="meep.network.send:{kind}"
                return meep.fetch("http://{Host}:81/script")
            Numbers to=1
                Fetch "http://{Host}/named"
                    Sink as Named @no-errors
                Fetch "http://{Host}:81/fetch"
                    Sink as Fetched @errors
                Fetch "https://{Host}:81/fetch"
                    Sink as Secured @errors
                Send "http://{Host}:81/send" text="hello"
                    Sink as Sent @errors
                Send "ws://{Host}:81/socket" text="hello" tries=1
                    Sink as Socket @errors
                Calc Get
                    Sink as Scripted @errors
            """);

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(run.At("Named").Single().ToText()).IsEqualTo("by proxy");
        await Assert.That(proxy.Requests).IsEquivalentTo([$"GET http://{Host}/named"]);
        // They fail only because there's no such name to connect to, not because of where the proxy is.
        foreach (var held in (string[])["Fetched", "Secured", "Sent", "Socket", "Scripted"])
            await Assert.That(run.At(held).Single().ToText()).DoesNotContain("127.0.0.1").Because($"{held} connects directly");
    }

    [Test]
    public async Task Pipelines_and_plugins_on_this_machine_are_downloaded_without_the_proxy()
    {
        using var proxy = new ProxyForEverything();
        using var server = new RecordingServer("in person").Start();

        var here = await MeepHttp.Client.GetStringAsync(new Uri($"http://localhost:{server.Port}/notes.meep"));
        var there = await MeepHttp.Client.GetStringAsync(new Uri($"http://{ProxyForEverything.Elsewhere}/notes.meep"));

        await Assert.That(proxy.Strays).IsEmpty();
        await Assert.That(here).IsEqualTo("in person");
        await Assert.That(there).IsEqualTo("by proxy");
    }

    // NuGet reads http_proxy for itself, and leaves any other proxy to .NET.
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_NuGet_feed_on_this_machine_is_read_without_the_proxy(bool fromVariable)
    {
        using var proxy = new ProxyForEverything(inVariable: fromVariable);
        using var lab = new PluginLab();
        var packages = lab.SignedFeed();
        await using var feed = new TestServer(context => ServeFeedAsync(context, packages));
        var installer = new PluginInstaller(lab.Options with { NuGetFeedsVariable = $"{feed.Url}/index.json" });
        var away = new PluginInstaller(lab.Options with { NuGetFeedsVariable = $"https://{ProxyForEverything.Elsewhere}/index.json" });
        var plugin = new PluginDirective(PluginOrigin.NuGet, "Meep2.TestPlugin", "1.0.0", null, default);

        // NuGet tries again for some seconds, so it's stopped once it has asked.
        using var asked = new CancellationTokenSource();
        var failing = away.InstallAsync(plugin, cancellationToken: asked.Token);
        await Wait.Until(() => proxy.Requests.Contains($"CONNECT {ProxyForEverything.Elsewhere}:443"));
        await asked.CancelAsync();
        await Assert.That(async () => { await failing; }).ThrowsException();
        var installed = await installer.InstallAsync(plugin);

        await Assert.That(proxy.Strays).IsEmpty();
        await Assert.That(installed.Packages.Count).IsEqualTo(2);
    }

    [Test]
    public async Task The_gateway_reaches_a_pipeline_on_this_machine_without_the_proxy()
    {
        using var proxy = new ProxyForEverything();
        await using var pipeline = new FakeMcpServer();
        var away = new GatewayServer { Name = "away", Endpoint = new Uri($"https://{ProxyForEverything.Elsewhere}/mcp/") };

        await Assert.That(async () => { await HttpMcpGatewayUpstream.ConnectAsync(away, null); }).ThrowsException();
        await using var upstream = await HttpMcpGatewayUpstream.ConnectAsync(new GatewayServer { Name = "home", Endpoint = new Uri(pipeline.Url) }, "abc");

        await Assert.That(proxy.Requests).Contains($"CONNECT {ProxyForEverything.Elsewhere}:443");
        await Assert.That(proxy.Strays).IsEmpty();
        await Assert.That(pipeline.LastAuthorization).IsEqualTo("Bearer abc");
    }

    [Test]
    public async Task A_client_reaches_a_daemon_on_this_machine_without_the_proxy()
    {
        using var proxy = new ProxyForEverything();
        await using var lab = await DaemonLab.StartAsync(("ticker.meep", "Interval 20ms\n    WriteLine \"{msg}\"\n"));
        using var server = new RecordingServer("in person").Start();
        using var remote = new DaemonClient(new DaemonConnection { Address = $"https://localhost:{server.Port}" });
        using var away = new DaemonClient(new DaemonConnection { Address = $"https://{ProxyForEverything.Elsewhere}" });

        // Its socket, for requests and a WebSocket.
        await lab.Client.ListAsync();
        await using (await lab.Client.OpenSocketAsync())
        {
        }
        // An address, where nothing speaks TLS, so it fails either way.
        await Assert.That(async () => { await remote.ListAsync(); }).ThrowsException();
        await Assert.That(async () => { await away.ListAsync(); }).ThrowsException();

        await Assert.That(proxy.Requests).Contains($"CONNECT {ProxyForEverything.Elsewhere}:443");
        await Assert.That(proxy.Strays).IsEmpty();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Telemetry_reaches_a_collector_on_this_machine_without_the_proxy(bool named)
    {
        using var home = new TemporaryFolder();
        using var proxy = new RecordingServer("by proxy").Start();
        using var collector = new RecordingServer("").Start();
        var file = home.Write("feed.meep", $"""
            Interval 20ms count=1
                Fetch "http://{ProxyForEverything.Elsewhere}/feed"
                    WriteLine "{"{msg.Text}"}"
            """);
        var address = $"http://127.0.0.1:{collector.Port}";
        // With --otlp it's OTLP over HTTP, and with only the standard variable, gRPC, which the exporter makes a client of its own for.
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "meep.exe" : "meep"), named ? ["run", "--otlp", address, "--sample", "1", file] : ["run", "--sample", "1", file])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.Environment["MEEP_HOME"] = home.Path;
        start.Environment["http_proxy"] = $"http://127.0.0.1:{proxy.Port}";
        start.Environment.Remove("no_proxy");
        start.Environment.Remove("NO_PROXY");
        if (!named)
            start.Environment["OTEL_EXPORTER_OTLP_ENDPOINT"] = address;
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await Wait.For(process.WaitForExitAsync(), TimeSpan.FromSeconds(30));

        await Assert.That(await output).Contains("by proxy").Because(await error);
        await Assert.That(proxy.Requests).IsEquivalentTo([$"GET http://{ProxyForEverything.Elsewhere}/feed"]);
        await Assert.That(collector.Requests).Contains(named ? "POST /v1/traces" : "PRI *");
    }

    // A NuGet feed over HTTP, of the packages in a folder: its index, each package's versions, and the packages.
    private static async Task ServeFeedAsync(HttpListenerContext context, string packages)
    {
        var path = context.Request.Url!.AbsolutePath;
        if (path == "/index.json")
        {
            await TestServer.Reply(context, 200, $$"""{"version":"3.0.0","resources":[{"@id":"http://{{context.Request.Url.Authority}}/packages/","@type":"PackageBaseAddress/3.0.0"}]}""");
            return;
        }
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        // A package's own files, not those of one whose ID starts with the same words: a version starts with a digit.
        var files = Directory.GetFiles(packages, "*.nupkg").Where(file => Path.GetFileName(file) is var name
            && name.StartsWith(parts[1] + ".", StringComparison.OrdinalIgnoreCase) && char.IsAsciiDigit(name[parts[1].Length + 1])).ToList();
        if (files.Count == 0)
        {
            await TestServer.Reply(context, 404, "");
            return;
        }
        if (parts[^1] == "index.json")
        {
            var versions = files.Select(file => $"\"{Path.GetFileNameWithoutExtension(file)[(parts[1].Length + 1)..]}\"");
            await TestServer.Reply(context, 200, $$"""{"versions":[{{string.Join(",", versions)}}]}""");
            return;
        }
        var package = await File.ReadAllBytesAsync(files.Single(file => Path.GetFileName(file).Equals(parts[^1], StringComparison.OrdinalIgnoreCase)));
        context.Response.ContentLength64 = package.Length;
        await context.Response.OutputStream.WriteAsync(package);
        context.Response.Close();
    }
}
