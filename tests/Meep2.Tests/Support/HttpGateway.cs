using Meep2.Mcp;
using ModelContextProtocol.Client;

namespace Meep2.Tests.Support;

/// <summary><c>meep-mcp pipelines --http</c>, in this process, in front of one pipeline called home.</summary>
public sealed class HttpGateway : IAsyncDisposable
{
    private const string Token = "http-secret";
    private readonly CancellationTokenSource _stopping = new();
    private readonly HttpClient _proxy = new();
    private readonly Uri _address;
    private readonly Task _running;

    private HttpGateway(string upstream)
    {
        _address = new Uri($"http://127.0.0.1:{TestServer.FreePort()}/mcp/");
        var options = new MeepMcpGatewayOptions { Servers = [new GatewayServer { Name = "home", Url = upstream, Endpoint = new Uri(upstream) }] };
        _running = Task.Run(() => MeepMcpGatewayServer.RunHttpAsync(options, (_, _) => ValueTask.FromResult(""), _address, Token, _stopping.Token));
    }

    /// <summary>Starts one, and waits until it answers.</summary>
    /// <param name="upstream">The address of the pipeline's MCP server.</param>
    public static async Task<HttpGateway> StartAsync(string upstream)
    {
        var gateway = new HttpGateway(upstream);
        using var probe = new HttpClient();
        await Wait.Until(async () =>
        {
            if (gateway._running.IsFaulted)
                await gateway._running;
            try
            {
                using var response = await probe.GetAsync(gateway._address);
                return response.StatusCode == System.Net.HttpStatusCode.Unauthorized;
            }
            catch (HttpRequestException)
            {
                return false;
            }
        });
        return gateway;
    }

    /// <summary>Connects a client. They all share a pool of connections to the gateway, as a proxy's clients do.</summary>
    /// <param name="headers">What a proxy in front of the gateway adds to each of its requests; none for a client that has no proxy.</param>
    public Task<McpClient> ConnectAsync(params (string Name, string Value)[] headers)
    {
        var all = headers.ToDictionary(header => header.Name, header => header.Value);
        all["Authorization"] = "Bearer " + Token;
        return McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = _address,
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = all,
        }, _proxy));
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        try
        {
            await Wait.For(_running);
        }
        catch (OperationCanceledException)
        {
            // It stopped when it was told to.
        }
        _stopping.Dispose();
        _proxy.Dispose();
    }
}
