using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Meep2.SDK.Messages;

namespace Meep2.SDK.Security;

/// <summary>
/// What a client sent to prove it holds a credential's key when it connected to a Listen over TCP or a WebSocket
/// (Q253): its credential, and an SSH signature over the Listen's challenge, the address it connected to and, under
/// TLS, the server's certificate. A Listen with <c>challenge=</c> makes one for each connection that answers, and
/// every message from that connection descends from it, so <c>Verify</c> can check it.
/// </summary>
/// <remarks>
/// <para>
/// Only the runtime can make one, through <see cref="Modules.ModuleContext.ProveConnection"/>, and only from a
/// challenge it issued and that hasn't been answered before, so a proof can't be replayed on another connection. A copy
/// made with <c>with</c> isn't <see cref="IsGenuine">genuine</see>, and <c>Verify</c> ignores it.
/// </para>
/// <para>
/// It says nothing until it's verified: <c>Verify</c> checks the credential against the trust store, the signature
/// with the credential's key, and the address against the names this machine answers to.
/// </para>
/// </remarks>
public sealed record ConnectionProof : Message, IRecordable<ConnectionProof>
{
    private ConnectionProof(string nonce, string address, string? binding, Credential credential, byte[] signature, bool encrypted, bool genuine = true)
    {
        Nonce = nonce;
        Address = address;
        Binding = binding;
        Credential = credential;
        Signature = signature;
        Encrypted = encrypted;
        IsGenuine = genuine;
    }

    // A copy is a new message no Listen made, so it isn't genuine.
    private ConnectionProof(ConnectionProof original)
        : base(original)
    {
        Nonce = original.Nonce;
        Address = original.Address;
        Binding = original.Binding;
        Credential = original.Credential;
        Signature = original.Signature;
        Encrypted = original.Encrypted;
    }

    /// <summary>The challenge the Listen sent.</summary>
    public string Nonce { get; }

    /// <summary>The address the client says it connected to, as it signed it, such as <c>wss://pi.local:8443/feed/</c>.</summary>
    public string Address { get; }

    /// <summary>
    /// Under TLS, the SHA-256 of the server's certificate, in lower-case hexadecimal, as the Listen presented it and the
    /// signature must cover; null on a connection without TLS.
    /// </summary>
    public string? Binding { get; }

    /// <summary>The credential the client presented.</summary>
    public Credential Credential { get; }

    /// <summary>The client's SSH signature, in its binary form, in the <see cref="ConnectionChallenge.Namespace"/> namespace.</summary>
    public ReadOnlyMemory<byte> Signature { get; }

    /// <summary>Whether the connection is encrypted by TLS. Without it, someone in the middle could take the connection over after the challenge.</summary>
    public bool Encrypted { get; }

    /// <summary>Whether the runtime made this from a challenge it issued, rather than it being a copy of one.</summary>
    public bool IsGenuine { get; }

    /// <summary>What <c>Verify</c> found the first time it checked the signature, kept so each message isn't checked again: null until then.</summary>
    internal string? SignatureProblem { get; set; }

    /// <summary>Whether <c>Verify</c> has checked the signature yet.</summary>
    internal bool SignatureChecked { get; set; }

    /// <summary>Recorded as the challenge, the answer and its signature, and whether a Listen here made it (Q429).</summary>
    static void IRecordable<ConnectionProof>.Write(ConnectionProof message, RecordWriter writer)
    {
        writer.Write("Nonce", message.Nonce);
        writer.Write("Address", message.Address);
        writer.Write("Binding", message.Binding);
        writer.Write("Credential", message.Credential);
        writer.Write("Signature", message.Signature);
        writer.Write("Encrypted", message.Encrypted);
        writer.Write("Genuine", message.IsGenuine);
    }

    /// <summary>
    /// Read as a proof no Listen here made, so it isn't genuine, unless the recording vouches that its challenge was
    /// issued, as a signed one from a daemon trusted here does, and says a Listen made it (Q436). A proof that wasn't
    /// genuine when it was recorded never is, so replaying a file into a pipeline that records and signs can't make one.
    /// <c>Verify</c> checks its signature again as usual.
    /// </summary>
    static ConnectionProof IRecordable<ConnectionProof>.Read(RecordReader reader) => new(
        reader.Need<string>("Nonce"),
        reader.Need<string>("Address"),
        reader.Read<string>("Binding"),
        reader.Need<Credential>("Credential"),
        reader.Read<ReadOnlyMemory<byte>>("Signature").ToArray(),
        reader.Read<bool>("Encrypted"),
        genuine: reader.VouchedFor && reader.Read<bool>("Genuine"));

    /// <summary>Makes a proof from a client's answer to a challenge the runtime issued, using up the challenge.</summary>
    /// <exception cref="FormatException">The answer can't be read, or the challenge isn't one the runtime issued and has outstanding.</exception>
    internal static ConnectionProof From(string nonce, string answer, string? binding, bool encrypted)
    {
        if (!ConnectionChallenge.TryReadAnswer(answer, out var address, out var credentialText, out var signature))
            throw new FormatException("The answer to the challenge isn't MEEP-PROOF 1, an address, a credential and a signature.");
        Credential credential;
        try
        {
            credential = Credential.Parse(credentialText);
        }
        catch (FormatException exception)
        {
            throw new FormatException($"The answer's credential can't be read: {exception.Message}", exception);
        }
        if (!Challenges.Answer(nonce))
            throw new FormatException("The challenge it answers wasn't issued here, has been answered already, or has lapsed.");
        return new ConnectionProof(nonce, address, binding, credential, signature, encrypted);
    }

    /// <summary>
    /// This proof, if it descends from <paramref name="credential"/>, or from nothing yet, as it then will; or another
    /// of the same connection that does. Unlike a copy made with <c>with</c>, that's as genuine as this one. A client
    /// certificate TLS proved stays between them.
    /// </summary>
    internal ConnectionProof Under(Message credential)
    {
        var above = Parent is Certificate { ProvenByTls: true } tls ? tls.Under(credential) : credential;
        if (Parents.Count == 1 && ReferenceEquals(Parents[0], above))
            return this;
        var proof = Parents.Count == 0
            ? this
            : new ConnectionProof(Nonce, Address, Binding, Credential, Signature.ToArray(), Encrypted, IsGenuine)
            {
                SignatureProblem = SignatureProblem,
                SignatureChecked = SignatureChecked,
            };
        proof.SetParents(new Parents(above));
        return proof;
    }

    /// <inheritdoc/>
    public override string ToText() => $"{Credential.KeyId}'s answer to a challenge at {Address}";
}

/// <summary>
/// The connection challenge Listen.TCP and Listen.WebSocket send with <c>challenge=</c>, and how a client answers it
/// (Q253). Each side is one line of text: a WebSocket text message, or on TCP, a line ending in a line feed, before
/// any other message.
/// </summary>
/// <remarks>
/// <code>
/// server: MEEP-CHALLENGE 1 &lt;nonce&gt;
/// client: MEEP-PROOF 1 &lt;address&gt; &lt;credential, base64&gt; &lt;signature, base64&gt;
/// </code>
/// The signature is an SSH signature (<c>ssh-keygen -Y sign -n meep-connection</c>), in its binary form, of
/// <see cref="SignedData"/>: the nonce, the address the client connected to (<c>ws://</c>, <c>wss://</c> or
/// <c>tcp://</c>, with its host and port as the client wrote them, and a WebSocket's path), and under TLS the SHA-256
/// of the server's certificate as the client received it, which ties the proof to that server.
/// </remarks>
public static class ConnectionChallenge
{
    /// <summary>The SSH signature namespace connections are proven in.</summary>
    public const string Namespace = "meep-connection";

    /// <summary>What a challenge line starts with.</summary>
    public const string ChallengeWord = "MEEP-CHALLENGE";

    /// <summary>What an answer line starts with.</summary>
    public const string ProofWord = "MEEP-PROOF";

    /// <summary>The challenge line for a nonce.</summary>
    public static string ChallengeLine(string nonce) => $"{ChallengeWord} 1 {nonce}";

    /// <summary>Reads a challenge line, giving its nonce.</summary>
    public static bool TryReadChallenge(string line, out string nonce)
    {
        ArgumentNullException.ThrowIfNull(line);
        nonce = "";
        if (line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries) is not [ChallengeWord, "1", var found] || found.Length is < 16 or > 128)
            return false;
        nonce = found;
        return true;
    }

    /// <summary>What a client signs: the nonce, the address it connected to, and the server's certificate's hash, if any.</summary>
    public static byte[] SignedData(string nonce, string address, string? binding) =>
        Encoding.UTF8.GetBytes($"meep-connection 1\nnonce: {nonce}\naddress: {address}\nbinding: {binding ?? "none"}\n");

    /// <summary>The answer line: the address the client connected to, its credential and its signature.</summary>
    /// <param name="address">The address the client connected to, as it signed it.</param>
    /// <param name="credential">The credential, as a <c>-cert.pub</c> file has it or its base64 alone.</param>
    /// <param name="signature">The SSH signature, binary.</param>
    public static string AnswerLine(string address, string credential, ReadOnlySpan<byte> signature)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(address);
        ArgumentException.ThrowIfNullOrWhiteSpace(credential);
        if (address.Any(char.IsWhiteSpace))
            throw new ArgumentException("An address to answer for can't have spaces.", nameof(address));
        var parts = credential.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var base64 = parts.Length >= 2 ? parts[1] : parts[0];
        return $"{ProofWord} 1 {address} {base64} {Convert.ToBase64String(signature)}";
    }

    /// <summary>Reads an answer line.</summary>
    public static bool TryReadAnswer(string line, out string address, out string credential, out byte[] signature)
    {
        ArgumentNullException.ThrowIfNull(line);
        address = credential = "";
        signature = [];
        if (line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries) is not [ProofWord, "1", var at, var key, var signed])
            return false;
        try
        {
            signature = Convert.FromBase64String(signed);
        }
        catch (FormatException)
        {
            return false;
        }
        address = at;
        credential = key;
        return true;
    }

    /// <summary>The binding for a server's certificate: its SHA-256, in lower-case hexadecimal, or null for none.</summary>
    public static string? BindingOf(X509Certificate? certificate) =>
        certificate is null ? null : Convert.ToHexStringLower(SHA256.HashData(certificate.GetRawCertData()));
}

/// <summary>
/// The challenges Listens have sent and are waiting to have answered, each answerable once, within a minute. Bounded,
/// so connections that never answer can't fill it.
/// </summary>
internal static class Challenges
{
    private const int Most = 100_000;
    private static readonly TimeSpan s_answerWithin = TimeSpan.FromMinutes(1);
    private static readonly ConcurrentDictionary<string, long> s_outstanding = new(StringComparer.Ordinal);

    /// <summary>A new challenge, outstanding until answered or a minute has passed.</summary>
    /// <exception cref="InvalidOperationException">Too many are outstanding.</exception>
    public static string Issue()
    {
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (s_outstanding.Count >= Most)
        {
            foreach (var (nonce, issued) in s_outstanding)
            {
                if (System.Diagnostics.Stopwatch.GetElapsedTime(issued, now) > s_answerWithin)
                    s_outstanding.TryRemove(nonce, out _);
            }
            if (s_outstanding.Count >= Most)
                throw new InvalidOperationException("Too many connections are waiting to answer a challenge.");
        }
        var made = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)).Replace('+', '-').Replace('/', '_');
        s_outstanding[made] = now;
        return made;
    }

    /// <summary>Uses up a challenge: true if it was outstanding and not too old.</summary>
    public static bool Answer(string nonce) =>
        s_outstanding.TryRemove(nonce, out var issued) && System.Diagnostics.Stopwatch.GetElapsedTime(issued) <= s_answerWithin;

    /// <summary>Forgets a challenge that won't be answered, as when its connection closes first.</summary>
    public static void Forget(string nonce) => s_outstanding.TryRemove(nonce, out _);
}
