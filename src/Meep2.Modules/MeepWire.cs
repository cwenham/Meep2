using System.Buffers;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Meep2.Codec;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Tables;

namespace Meep2.Modules;

/// <summary>
/// What the sender says after answering the receiver's challenge: who it is, the session its messages are numbered in,
/// and a challenge for the receiver (meep-transport.md, "A connection").
/// </summary>
/// <param name="Session">The sending Send's session, the same across reconnects, so the receiver drops what it's taken before.</param>
/// <param name="Nonce">The sender's challenge, for the receiver to answer.</param>
/// <param name="Clock">The sender's clock, in Unix milliseconds.</param>
/// <param name="Daemon">The sending daemon's ID, if it has one.</param>
/// <param name="Origin">
/// The Send its messages come from, as <see cref="Peers.Origin"/> writes it, for the receiver to count them by; null if
/// it has none, or the receiver's host isn't one to tell (<see cref="MeepHosts.MayTell"/>).
/// </param>
internal sealed record MeepHello(Guid Session, string Nonce, long Clock, string? Daemon, string? Origin = null)
{
    public const string Word = "MEEP-HELLO";

    public string ToLine() => $"{Word} 1 {JsonSerializer.Serialize(new Dictionary<string, object?>
    {
        ["session"] = Session.ToString("N"),
        ["nonce"] = Nonce,
        ["clock"] = Clock,
        ["daemon"] = Daemon,
        ["origin"] = Origin,
    })}";

    public static MeepHello? Read(string line)
    {
        if (MeepWire.Json(line, Word) is not { } json)
            return null;
        if (!Guid.TryParse(MeepWire.Text(json, "session"), out var session) || MeepWire.Text(json, "nonce") is not { Length: >= 16 and <= 128 } nonce)
            return null;
        var origin = MeepWire.Text(json, "origin");
        return new MeepHello(session, nonce, MeepWire.Number(json, "clock"), MeepWire.Text(json, "daemon"), Peers.IsOrigin(origin) ? origin : null);
    }
}

/// <summary>
/// What the receiver says once it has answered the sender's challenge: where to carry on from, how many it will take,
/// and which ancestors its pipeline reads (Q455).
/// </summary>
/// <param name="Through">The highest sequence number of the session it has taken already.</param>
/// <param name="Window">How many messages past that it will take.</param>
/// <param name="Fam">The names its pipeline reads with <c>fam.X</c>.</param>
/// <param name="Clock">The receiver's clock, in Unix milliseconds.</param>
/// <param name="Daemon">The receiving daemon's ID, if it has one.</param>
/// <param name="Held">
/// Milliseconds from the sender's answer arriving to the receiver sending its own: how long it took checking one and
/// signing the other, which the sender takes off the round trip it measured.
/// </param>
internal sealed record MeepWelcome(long Through, int Window, IReadOnlyList<string> Fam, long Clock, string? Daemon, long Held)
{
    public const string Word = "MEEP-WELCOME";

    public string ToLine() => $"{Word} 1 {JsonSerializer.Serialize(new Dictionary<string, object?>
    {
        ["through"] = Through,
        ["window"] = Window,
        ["fam"] = Fam,
        ["clock"] = Clock,
        ["daemon"] = Daemon,
        ["held"] = Held,
    })}";

    public static MeepWelcome? Read(string line)
    {
        if (MeepWire.Json(line, Word) is not { } json)
            return null;
        var fam = json.TryGetProperty("fam", out var names) && names.ValueKind == JsonValueKind.Array
            ? names.EnumerateArray().Where(n => n.ValueKind == JsonValueKind.String).Select(n => n.GetString()!).Take(1024).ToList()
            : [];
        var window = (int)Math.Clamp(MeepWire.Number(json, "window"), 1, 1 << 20);
        return new MeepWelcome(Math.Max(0, MeepWire.Number(json, "through")), window, fam, MeepWire.Number(json, "clock"), MeepWire.Text(json, "daemon"),
            Math.Max(0, MeepWire.Number(json, "held")));
    }
}

/// <summary>The pieces of a meep:// connection both ends use: its lines of text, its frames, and its certificate.</summary>
internal static class MeepWire
{
    /// <summary>The longest line of the handshake, in bytes.</summary>
    public const int MaxLine = 64 * 1024;

    /// <summary>How long each side has to say each line of the handshake.</summary>
    public static readonly TimeSpan HandshakeWithin = TimeSpan.FromSeconds(30);

    /// <summary>The subprotocol a meep:// WebSocket asks for.</summary>
    public const string Subprotocol = "meep.1";

    /// <summary>A line's JSON after its word and version, or null if it isn't that line.</summary>
    public static JsonElement? Json(string line, string word)
    {
        var start = $"{word} 1 ";
        if (!line.StartsWith(start, StringComparison.Ordinal))
            return null;
        try
        {
            using var document = JsonDocument.Parse(line[start.Length..], new JsonDocumentOptions { MaxDepth = 4 });
            return document.RootElement.ValueKind == JsonValueKind.Object ? document.RootElement.Clone() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string? Text(JsonElement json, string name) =>
        json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    public static long Number(JsonElement json, string name) =>
        json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : 0;

    /// <summary>Sends a line of the handshake.</summary>
    public static Task SendLineAsync(WebSocket socket, string line, CancellationToken cancellationToken) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(line), WebSocketMessageType.Text, endOfMessage: true, cancellationToken);

    /// <summary>The next line of the handshake, or null if the socket closed or sent something else first.</summary>
    public static async Task<string?> ReceiveLineAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        using var within = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        within.CancelAfter(HandshakeWithin);
        var buffer = new ArrayBufferWriter<byte>(1024);
        ValueWebSocketReceiveResult result;
        do
        {
            if (buffer.WrittenCount >= MaxLine)
                return null;
            result = await socket.ReceiveAsync(buffer.GetMemory(4096), within.Token).ConfigureAwait(false);
            if (result.MessageType != WebSocketMessageType.Text)
                return null;
            buffer.Advance(result.Count);
        }
        while (!result.EndOfMessage);
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>Sends frames, packed into the connection's stream, as one binary message.</summary>
    public static Task SendFramesAsync(WebSocket socket, PeerPacker packer, IEnumerable<PeerFrame> frames, CancellationToken cancellationToken) =>
        socket.SendAsync(packer.Pack(frames), WebSocketMessageType.Binary, endOfMessage: true, cancellationToken);

    /// <summary>
    /// The frames each binary message finishes, until the socket closes. A text message, or a message past
    /// <paramref name="maxBytes"/> as it came, ends it with <see cref="RecordingFormatException"/>.
    /// </summary>
    public static async IAsyncEnumerable<PeerFrame> ReceiveFramesAsync(WebSocket socket, PeerUnpacker unpacker, int maxBytes, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var buffer = new ArrayBufferWriter<byte>(64 * 1024);
        while (true)
        {
            buffer.ResetWrittenCount();
            ValueWebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(buffer.GetMemory(16 * 1024), cancellationToken).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                    yield break;
                if (result.MessageType != WebSocketMessageType.Binary)
                    throw new RecordingFormatException("A text message came after the handshake, where only frames may.");
                buffer.Advance(result.Count);
                if (buffer.WrittenCount > maxBytes)
                    throw new RecordingFormatException($"A message of more than {maxBytes} bytes came, more than this end takes.");
            }
            while (!result.EndOfMessage);
            foreach (var frame in unpacker.Unpack(buffer.WrittenSpan))
                yield return frame;
        }
    }

    /// <summary>Closes a socket with a reason, if it's still open, without waiting long for the other end.</summary>
    public static async Task CloseAsync(WebSocket socket, WebSocketCloseStatus status, string why)
    {
        if (socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived))
            return;
        // A close's reason is at most 123 bytes.
        var reason = why;
        while (Encoding.UTF8.GetByteCount(reason) > 123)
            reason = reason[..^2] + "…";
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await socket.CloseOutputAsync(status, reason, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or ObjectDisposedException or IOException)
        {
            // It went first.
        }
    }

    /// <summary>The clock now, in Unix milliseconds.</summary>
    public static long Now(TimeProvider clock) => clock.GetUtcNow().ToUnixTimeMilliseconds();
}

/// <summary>
/// The certificate a meep:// Listen presents when it isn't given one: self-signed, made once for the process, since
/// both daemons sign its hash and their credentials say who they are, not the certificate (Q451). Every such Listen
/// presents the one certificate, pinned in the pool for the life of the process (Q681).
/// </summary>
internal static class MeepCertificate
{
    /// <summary>Rents the process's certificate, for a server to present.</summary>
    public static CertificateLease Rent() => CertificatePool.Shared.RentPinned("meep://", Make);

    private static X509Certificate2 Make()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN=meep {Environment.MachineName}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], critical: false));
        var now = DateTimeOffset.UtcNow;
        return CertificateFiles.ForTls(request.CreateSelfSigned(now.AddDays(-1), now.AddYears(10)));
    }
}

/// <summary>Sent by a meep:// Send with <c>connections=true</c> when its connection to the other daemon opens.</summary>
[Table("MeepConnections")]
public sealed record MeepConnected : Message
{
    /// <summary>The address, as the Send wrote it.</summary>
    public required string Url { get; init; }

    /// <summary>The other daemon's credential's key ID.</summary>
    public string? Peer { get; init; }

    /// <summary>How far the other daemon's clock is ahead of this one's, as the handshake measured it, round trip included.</summary>
    public TimeSpan ClockOffset { get; init; }

    /// <inheritdoc/>
    public override string ToText() => $"Connected to {Peer ?? "the daemon"} at {Url}";
}

/// <summary>Sent by a meep:// Send with <c>connections=true</c> when its connection ends, or couldn't be made.</summary>
[Table("MeepDisconnections")]
public sealed record MeepDisconnected : Message
{
    /// <summary>The address, as the Send wrote it.</summary>
    public required string Url { get; init; }

    /// <summary>Why.</summary>
    public required string Reason { get; init; }

    /// <summary>How many messages are waiting to be sent, or to be acknowledged.</summary>
    public int Waiting { get; init; }

    /// <inheritdoc/>
    public override string ToText() => $"Not connected to {Url}: {Reason}";
}
