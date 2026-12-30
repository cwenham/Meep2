using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Meep2.Tests.Support;

/// <summary>
/// A small HTTP server on this machine that keeps what each request asked for and answers it, whatever name it was
/// reached by. It can stand in for a proxy too, which is asked for a whole address, or to connect to one.
/// </summary>
/// <remarks>
/// Its answers say who gave them: <paramref name="name"/> is the body of each. A request to connect, as a proxy gets for
/// a WebSocket or TLS, is refused, and a connection that isn't plain HTTP is closed.
/// </remarks>
/// <param name="name">What it answers with.</param>
/// <param name="redirects">Where it redirects to, by the target asked for.</param>
public sealed class RecordingServer(string name, IReadOnlyDictionary<string, string>? redirects = null) : IDisposable
{
    private readonly TcpListener _listener = Listening();

    /// <summary>Its port on 127.0.0.1.</summary>
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>What it was asked for, as in <c>GET /feed</c>; a proxy is asked <c>GET http://example.com/feed</c> or <c>CONNECT example.com:443</c>.</summary>
    public ConcurrentQueue<string> Requests { get; } = [];

    /// <summary>The bodies it was sent.</summary>
    public ConcurrentQueue<string> Bodies { get; } = [];

    /// <summary>Starts answering.</summary>
    public RecordingServer Start()
    {
        _ = AcceptAsync();
        return this;
    }

    /// <inheritdoc/>
    public void Dispose() => _listener.Dispose();

    private static TcpListener Listening()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return listener;
    }

    private async Task AcceptAsync()
    {
        while (true)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync();
            }
            catch (Exception exception) when (exception is SocketException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }
            _ = AnswerAsync(client);
        }
    }

    private async Task AnswerAsync(TcpClient client)
    {
        using var connection = client;
        try
        {
            using var reader = new StreamReader(client.GetStream(), Encoding.Latin1);
            var asked = await reader.ReadLineAsync() ?? "";
            var end = asked.LastIndexOf(" HTTP/", StringComparison.Ordinal);
            if (end < 0)
                return;
            asked = asked[..end];
            var length = 0;
            while (await reader.ReadLineAsync() is { Length: > 0 } header)
            {
                if (header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                    length = int.Parse(header["Content-Length:".Length..], System.Globalization.CultureInfo.InvariantCulture);
            }
            if (length > 0)
            {
                var body = new char[length];
                await reader.ReadBlockAsync(body);
                Bodies.Enqueue(new string(body));
            }
            Requests.Enqueue(asked);
            var target = asked[(asked.IndexOf(' ', StringComparison.Ordinal) + 1)..];
            var answer = asked.StartsWith("CONNECT ", StringComparison.Ordinal) ? "HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0"
                : redirects?.GetValueOrDefault(target) is { } location ? $"HTTP/1.1 302 Found\r\nLocation: {location}\r\nContent-Length: 0"
                : $"HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: {name.Length}";
            var text = answer.Contains(" 200 ", StringComparison.Ordinal) ? name : "";
            await client.GetStream().WriteAsync(Encoding.Latin1.GetBytes($"{answer}\r\nConnection: close\r\n\r\n{text}"));
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            // The client went away.
        }
    }
}

/// <summary>
/// A proxy that every request in the process goes through unless something keeps it from it, as with <c>http_proxy</c>
/// set, until this is disposed. A test that uses one can't run beside any other, so it's marked <c>[NotInParallel]</c>.
/// </summary>
public sealed class ProxyForEverything : IDisposable
{
    /// <summary>A host that's only ever reached through the proxy, as there's no such name.</summary>
    public const string Elsewhere = "elsewhere.test";

    private readonly IWebProxy _usual = HttpClient.DefaultProxy;
    private readonly string? _variable = Environment.GetEnvironmentVariable(Variable);
    private readonly RecordingServer _server;
    private const string Variable = "http_proxy";

    /// <summary>Starts it, and has the process use it.</summary>
    /// <param name="redirects">Where it redirects to, by the address asked for.</param>
    /// <param name="inVariable">
    /// Whether <c>http_proxy</c> names it too, for a library that reads that for itself. .NET has read it by the time any
    /// test runs, so <see cref="HttpClient.DefaultProxy"/> is set whatever this is.
    /// </param>
    public ProxyForEverything(IReadOnlyDictionary<string, string>? redirects = null, bool inVariable = false)
    {
        _server = new RecordingServer("by proxy", redirects).Start();
        var address = $"http://127.0.0.1:{_server.Port}";
        HttpClient.DefaultProxy = new WebProxy(address);
        if (inVariable)
            Environment.SetEnvironmentVariable(Variable, address);
    }

    /// <summary>What it was asked for.</summary>
    public IReadOnlyList<string> Requests => [.. _server.Requests];

    /// <summary>What it was asked for that wasn't at <see cref="Elsewhere"/>, so should never have come to it.</summary>
    public IReadOnlyList<string> Strays => [.. _server.Requests.Where(asked => !asked.Contains(Elsewhere, StringComparison.Ordinal))];

    public void Dispose()
    {
        HttpClient.DefaultProxy = _usual;
        Environment.SetEnvironmentVariable(Variable, _variable);
        _server.Dispose();
    }
}
