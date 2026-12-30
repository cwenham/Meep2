using Meep2.Shared;
using System.Net.Sockets;
using System.Text;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;

namespace Meep2.Modules;

/// <summary>A TCP connection Send opened to a server. Writes from several branches queue up rather than interleave.</summary>
/// <remarks>
/// A connection that may reach only public or private addresses (Q313) connects only to such an address, and isn't
/// shared with Sends whose messages may reach anywhere.
/// </remarks>
internal sealed class TcpServerClient(string address, string host, int port, SendTcpParameters parameters, NetworkReach reach = NetworkReach.Any)
    : SharedClient(Key(host, port, reach), address, parameters.Tries, parameters.RetryDelay)
{
    public override string Endpoint { get; } = Peers.Endpoint(host, port);

    public override Exit Exit { get; } = Exit.To(host, encrypted: false);

    private readonly Framing _framing = Framing.For(parameters.End, parameters.Length);
    private readonly SemaphoreSlim _writing = new(1, 1);
    private volatile TcpClient? _client;

    public static string Key(string host, int port, NetworkReach reach = NetworkReach.Any) =>
        reach == NetworkReach.Any ? $"TCP {host}:{port}" : $"TCP {host}:{port} ({reach.Describe()} addresses only)";

    protected override async Task OpenAsync(CancellationToken cancellationToken)
    {
        var client = new TcpClient();
        try
        {
            client.Client.Dispose();
            client.Client = reach == NetworkReach.Any
                ? await Racing.ConnectAsync(host, port, cancellationToken).ConfigureAwait(false)
                : await Reaching.ConnectAsync(host, port, reach, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            client.Dispose();
            throw;
        }
        if (parameters.Credential is { } credential && parameters.Identity is { } identity)
        {
            try
            {
                await AnswerAsync(client.GetStream(), credential, identity, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }
        _client = client;
    }

    // Answers the server's challenge, its first line, with the credential (Q253).
    private async Task AnswerAsync(Stream stream, string credential, string identity, CancellationToken cancellationToken)
    {
        using var within = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        within.CancelAfter(Proving.AnswerWithin);
        var (line, _) = await Proving.ReadLineAsync(stream, within.Token).ConfigureAwait(false);
        if (line is null)
            throw new IOException("the server closed the connection, or sent too much, before a challenge to answer with the credential");
        using var prover = ConnectionProver.Load(credential, identity);
        var answer = await prover.AnswerAsync(line, Address, server: null, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(Encoding.UTF8.GetBytes(answer + "\n"), cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    protected override async IAsyncEnumerable<object> ReadAsync()
    {
        var client = _client ?? throw new IOException("not connected");
        await foreach (var body in _framing.ReadAsync(client.GetStream(), parameters.MaxSize, CancellationToken.None).ConfigureAwait(false))
            yield return body;
    }

    protected override long SizeOf(object payload) => ((byte[])payload).Length;

    protected override async Task<long> WriteAsync(Message message, string? text, string? end, CancellationToken cancellationToken)
    {
        var client = _client ?? throw new IOException("not connected");
        var bytes = Encoding.UTF8.GetBytes(string.Concat(text ?? message.ToText(), end ?? parameters.End ?? _framing.Ending));
        await _writing.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var stream = client.GetStream();
            await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ObjectDisposedException exception)
        {
            throw new IOException("the connection has closed", exception);
        }
        finally
        {
            _writing.Release();
        }
        return bytes.Length;
    }

    protected override Task CloseConnectionAsync()
    {
        _client?.Dispose();
        return Task.CompletedTask;
    }

    protected override Message Incoming(object payload, long connection)
    {
        var body = (byte[])payload;
        return new TcpMessage(Encoding.UTF8.GetString(body)) { Body = body, RemoteAddress = Address, Connection = connection };
    }

    protected override Message Connected(long connection) => new TcpConnected { RemoteAddress = Address, Connection = connection };

    protected override Message Disconnected(long connection, string reason, int? status) =>
        new TcpDisconnected { RemoteAddress = Address, Connection = connection, Reason = reason };
}
