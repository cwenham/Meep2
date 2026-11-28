using System.Security.Cryptography.X509Certificates;
using System.Text;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;
using Meep2.Security;

namespace Meep2.Modules;

/// <summary>Whether a Listen on https:// or wss:// asks clients for a certificate (mutual TLS).</summary>
public enum ClientCertificates
{
    /// <summary>It doesn't ask.</summary>
    None,

    /// <summary>It asks, and takes connections without one too.</summary>
    Optional,

    /// <summary>It refuses, in the TLS handshake, a client without one.</summary>
    Required,
}

/// <summary>Whether Listen.TCP or Listen.WebSocket challenges each connection to prove who opened it (Q253).</summary>
public enum ChallengeMode
{
    /// <summary>No challenge.</summary>
    None,

    /// <summary>It sends a challenge, and takes connections that don't answer it, whose first message is then an ordinary one.</summary>
    Optional,

    /// <summary>It sends a challenge, and closes a connection whose first message isn't a good answer.</summary>
    Required,
}

/// <summary>What connections prove, as Listens attach it to the messages from them.</summary>
internal static class Proving
{
    /// <summary>The longest answer to a challenge read from a TCP connection, in bytes.</summary>
    public const int MaxAnswer = 16 * 1024;

    /// <summary>How long a client has to answer a challenge before a Listen that requires one gives up on it.</summary>
    public static readonly TimeSpan AnswerWithin = TimeSpan.FromSeconds(30);

    /// <summary>The certificate a TLS client proved it holds, if the connection has one, marked by the runtime.</summary>
    public static Certificate? TlsPeer(X509Certificate2? peer, ModuleContext context) =>
        peer is null ? null : context.ProvenByTls(peer);

    /// <summary>
    /// The client's answer to <paramref name="nonce"/> as a proof, descending from the TLS certificate if there's one,
    /// or null with the reason it isn't one.
    /// </summary>
    public static ConnectionProof? Prove(ModuleContext context, string nonce, string answer, string? binding, Certificate? tls, out string? why)
    {
        why = null;
        try
        {
            return context.ProveConnection(nonce, answer, binding, tls);
        }
        catch (FormatException exception)
        {
            why = exception.Message;
            return null;
        }
    }

    /// <summary>The binding for a Listen's own certificate under TLS, or null without TLS.</summary>
    public static string? BindingOf(X509Certificate2? certificate) => ConnectionChallenge.BindingOf(certificate);

    /// <summary>
    /// Reads one line from a TCP connection, byte by byte so nothing after it is read, up to <see cref="MaxAnswer"/>
    /// bytes, and returns it with the bytes read, or null if the connection ended or sent too much first.
    /// </summary>
    public static async Task<(string? Line, byte[] Read)> ReadLineAsync(Stream stream, CancellationToken cancellationToken)
    {
        var read = new List<byte>();
        var one = new byte[1];
        while (read.Count < MaxAnswer)
        {
            if (await stream.ReadAsync(one, cancellationToken).ConfigureAwait(false) == 0)
                return (null, [.. read]);
            read.Add(one[0]);
            if (one[0] == (byte)'\n')
                return (Encoding.UTF8.GetString([.. read]).TrimEnd('\r', '\n'), [.. read]);
        }
        return (null, [.. read]);
    }
}

/// <summary>
/// Answers a Listen's connection challenge for a Send with <c>credential=</c> and <c>identity=</c>: signs the challenge,
/// the address it connected to and, under TLS, the server's certificate, with the credential's key (Q253).
/// </summary>
/// <param name="credential">The credential, as its <c>-cert.pub</c> file has it.</param>
/// <param name="signer">Its key.</param>
internal sealed class ConnectionProver(string credential, SshSigner signer) : IDisposable
{
    /// <summary>
    /// Loads the credential and key a Send names, once the message, or the pipeline, is found to hold
    /// <c>meep.files.read</c> for each.
    /// </summary>
    public static ConnectionProver Load(string credentialFile, string identityFile)
    {
        var credential = File.ReadAllText(Meep2.Shared.HomeFolder.Expand(credentialFile)).Trim();
        _ = Credential.Parse(credential); // says now if it can't be read
        return new ConnectionProver(credential, SshSigner.FromFile(identityFile));
    }

    /// <summary>The answer line to a challenge line, or throws <see cref="IOException"/> if it isn't one.</summary>
    public async Task<string> AnswerAsync(string challenge, string address, X509Certificate? server, CancellationToken cancellationToken)
    {
        if (!ConnectionChallenge.TryReadChallenge(challenge, out var nonce))
            throw new IOException($"the server's first message wasn't a challenge to answer with the credential, but {Shorten(challenge)}");
        var signature = await signer.SignAsync(ConnectionChallenge.SignedData(nonce, address, ConnectionChallenge.BindingOf(server)), ConnectionChallenge.Namespace, cancellationToken).ConfigureAwait(false);
        return ConnectionChallenge.AnswerLine(address, credential, signature.ToBinary());
    }

    private static string Shorten(string text) => text.Length <= 60 ? $"\"{text}\"" : $"\"{text[..57]}…\"";

    public void Dispose() => signer.Dispose();
}

/// <summary>A stream that gives back bytes already read from it before the rest, for a line read ahead that wasn't an answer.</summary>
internal sealed class PrependedStream(byte[] first, Stream rest) : Stream
{
    private int _given;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (_given < first.Length)
        {
            var count = Math.Min(buffer.Length, first.Length - _given);
            first.AsSpan(_given, count).CopyTo(buffer);
            _given += count;
            return count;
        }
        return rest.Read(buffer);
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_given < first.Length)
            return Read(buffer.Span);
        return await rest.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
