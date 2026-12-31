using System.Net;
using Meep2.Mcp;
using Meep2.Modules;
using Meep2.SDK.Security;
using Meep2.Tests.Support;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol.Client;

namespace Meep2.Tests;

/// <summary>What the gateway tells a pipeline of where a client is, which decides how sensitive an answer may be (sensitivity.md, Q1004).</summary>
public class MeepMcpGatewayClientTests
{
    private const string For = "X-Forwarded-For", Proto = "X-Forwarded-Proto";

    [Test]
    [Arguments("X-Forwarded-For: 203.0.113.9", false)]
    [Arguments("X-Forwarded-For: 203.0.113.9\nX-Forwarded-Proto: http", false)]
    [Arguments("X-Forwarded-For: 203.0.113.9\nX-Forwarded-Proto: https", true)]
    [Arguments("X-Forwarded-For: 203.0.113.9, 192.0.2.1\nX-Forwarded-Proto: https, http", false)]
    [Arguments("X-Forwarded-For: 203.0.113.9, 192.0.2.1\nX-Forwarded-Proto: https, https", true)]
    [Arguments("Forwarded: for=203.0.113.9", false)]
    [Arguments("Forwarded: for=\"[2001:db8::9]\";proto=https", true)]
    [Arguments("X-Forwarded-For: ", false)]
    // Each that's there has to say https, since a proxy may write one and pass on the other as a client sent it (Q1008).
    [Arguments("Forwarded: for=me;proto=https\nX-Forwarded-For: 203.0.113.9\nX-Forwarded-Proto: http", false)]
    [Arguments("Forwarded: for=203.0.113.9;proto=http\nX-Forwarded-Proto: https", false)]
    [Arguments("Forwarded: for=203.0.113.9\nX-Forwarded-Proto: https", false)]
    [Arguments("Forwarded: for=203.0.113.9;proto=https\nX-Forwarded-Proto: https", true)]
    public async Task A_pipeline_is_told_what_a_proxy_says_of_a_client(string added, bool encrypted)
    {
        var headers = added.Split('\n').Select(line => line.Split(": ")).Select(parts => (Name: parts[0], Value: parts[1])).ToArray();
        await using var pipeline = new FakeMcpServer();
        await using var gateway = await HttpGateway.StartAsync(pipeline.Url);
        await using var client = await gateway.ConnectAsync(headers);

        await CallAsync(client, "hall");

        var call = pipeline.Calls.Single();
        foreach (var (name, value) in headers)
            await Assert.That(call.Headers.GetValueOrDefault(name)).IsEqualTo(value);
        var exit = ExitOf(call);
        await Assert.That(exit.Kind).IsEqualTo(ExitKind.Network);
        await Assert.That(exit.Encrypted).IsEqualTo(encrypted);
    }

    [Test]
    [Arguments("Forwarded", "for=203.0.113.9")]
    [Arguments(For, "203.0.113.9")]
    [Arguments(Proto, "https")]
    [Arguments("X-Forwarded-Host", "mcp.example.com")]
    [Arguments("X-Real-IP", "203.0.113.9")]
    [Arguments("Via", "1.1 mcp.example.com")]
    public async Task Any_one_header_that_shows_a_proxy_is_passed_on(string name, string value)
    {
        // Some proxies send only one of them (Q1002).
        await using var pipeline = new FakeMcpServer();
        await using var gateway = await HttpGateway.StartAsync(pipeline.Url);
        await using var client = await gateway.ConnectAsync((name, value));

        await CallAsync(client, "hall");

        await Assert.That(SaidOf(pipeline.Calls.Single())).IsEqualTo($"{name}: {value}");
        await Assert.That(ExitOf(pipeline.Calls.Single()).Kind).IsEqualTo(ExitKind.Network);
    }

    [Test]
    public async Task A_pipeline_is_told_nothing_of_a_client_on_this_machine()
    {
        await using var pipeline = new FakeMcpServer();
        await using var gateway = await HttpGateway.StartAsync(pipeline.Url);
        await using var client = await gateway.ConnectAsync();

        await CallAsync(client, "hall");

        await Assert.That(SaidOf(pipeline.Calls.Single())).IsEqualTo("");
        await Assert.That(ExitOf(pipeline.Calls.Single()).Kind).IsEqualTo(ExitKind.ThisMachine);
    }

    [Test]
    public async Task Calls_that_overlap_each_say_where_their_own_client_is()
    {
        const int clients = 24;
        await using var pipeline = new FakeMcpServer(together: clients * 2);
        await using var gateway = await HttpGateway.StartAsync(pipeline.Url);
        var connected = await Task.WhenAll(Enumerable.Range(0, clients).Select(async number =>
        {
            // One in three is on this machine, one is elsewhere over https and one over http.
            (string, string)[] headers = (number % 3) switch
            {
                0 => [],
                1 => [(For, $"203.0.113.{number}"), (Proto, "https")],
                _ => [(For, $"203.0.113.{number}"), (Proto, "http")],
            };
            var said = string.Join("; ", headers.Select(header => $"{header.Item1}: {header.Item2}"));
            return (Client: await gateway.ConnectAsync(headers), Said: said);
        }));

        // The pipeline answers none until all have come, two from each client.
        await Wait.For(Task.WhenAll(connected.SelectMany(each => new[] { each, each }).Select(each => CallAsync(each.Client, each.Said))));

        await Assert.That(pipeline.Calls.Count).IsEqualTo(clients * 2);
        foreach (var call in pipeline.Calls)
            await Assert.That(SaidOf(call)).IsEqualTo(call.Room);
        foreach (var (client, _) in connected)
            await client.DisposeAsync();
    }

    [Test]
    public async Task What_one_call_said_isnt_said_of_the_next()
    {
        await using var pipeline = new FakeMcpServer();
        await using var gateway = await HttpGateway.StartAsync(pipeline.Url);
        await using var here = await gateway.ConnectAsync();
        await using var elsewhere = await gateway.ConnectAsync((For, "203.0.113.9"), (Proto, "https"));

        foreach (var client in new[] { here, elsewhere, here, elsewhere, here })
            await CallAsync(client, "hall");

        await Assert.That(pipeline.Calls.Select(call => ExitOf(call).Kind)).IsEquivalentTo(
            [ExitKind.ThisMachine, ExitKind.Network, ExitKind.ThisMachine, ExitKind.Network, ExitKind.ThisMachine],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task What_the_gateway_asks_for_every_client_counts_as_for_one_elsewhere()
    {
        // The tools it lists as it starts are shown to clients anywhere.
        await using var pipeline = new FakeMcpServer();
        await using var gateway = await HttpGateway.StartAsync(pipeline.Url);

        await Assert.That(pipeline.Requests.Select(request => request.Method)).Contains("tools/list");
        foreach (var request in pipeline.Requests)
            await Assert.That(SaidOf(request)).IsEqualTo("Forwarded: for=unknown");
    }

    [Test]
    public async Task A_pipeline_that_wont_list_its_tools_for_clients_elsewhere_is_named()
    {
        await using var pipeline = new FakeMcpServer(listError: "The tools can't be listed for this client.");

        var error = await Assert.ThrowsAsync<MeepMcpConfigException>(() => HttpGateway.StartAsync(pipeline.Url));

        await Assert.That(error!.Message).Contains("\"home\"").And.Contains("The tools can't be listed for this client.");
    }

    [Test]
    public async Task A_client_nobody_has_placed_counts_as_elsewhere_and_unencrypted()
    {
        await using var pipeline = new FakeMcpServer();
        await using var upstream = await HttpMcpGatewayUpstream.ConnectAsync(new GatewayServer { Name = "home", Url = pipeline.Url, Endpoint = new Uri(pipeline.Url) }, token: null);

        await upstream.Tools[0].Call(new Dictionary<string, object?> { ["room"] = "hall" }, CancellationToken.None);

        var exit = ExitOf(pipeline.Calls.Single());
        await Assert.That(exit.Kind).IsEqualTo(ExitKind.Network);
        await Assert.That(exit.Encrypted).IsFalse();
    }

    [Test]
    public async Task A_client_over_stdio_is_on_this_machine()
    {
        await using var pipeline = new FakeMcpServer();
        using var folder = new TemporaryFolder();
        var servers = folder.Write("gateway.json", $$"""{ "servers": [ { "name": "home", "url": "{{pipeline.Url}}" } ] }""");
        await using var client = await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
        {
            Command = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "meep-mcp.exe" : "meep-mcp"),
            Arguments = ["pipelines", "--servers=" + servers],
        }));

        await CallAsync(client, "hall");

        await Assert.That(pipeline.Calls.Count).IsEqualTo(1);
        foreach (var request in pipeline.Requests)
            await Assert.That(SaidOf(request)).IsEqualTo("");
    }

    private static async Task CallAsync(McpClient client, string room)
    {
        var answer = await client.CallToolAsync("home.lights.on", new Dictionary<string, object?> { ["room"] = room });
        await Assert.That(answer.IsError ?? false).IsFalse();
    }

    // What a request said of the client it was made for.
    private static string SaidOf(McpRequest request) =>
        string.Join("; ", new[] { "Forwarded", For, Proto, "X-Forwarded-Host", "X-Real-IP", "Via" }.Where(request.Headers.ContainsKey).Select(name => $"{name}: {request.Headers[name]}"));

    // Where a Listen would take the client to be, whose rules Serve.MCP follows.
    private static Exit ExitOf(McpRequest request)
    {
        var http = new DefaultHttpContext();
        http.Connection.RemoteIpAddress = IPAddress.Loopback;
        foreach (var (name, value) in request.Headers)
            http.Request.Headers[name] = value;
        return Served.To(http);
    }
}
