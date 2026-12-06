using Meep2.Runtime.Verifying;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;
using Meep2.Security;

namespace Meep2.Runtime;

/// <summary>
/// Verifies the daemon's clients as <c>Verify</c> verifies messages, and checks what they may do as a gate checks a
/// message (phase 7). A client presents a credential with each request (<c>Meep-Credential</c>) and signs the request
/// with its key (HTTP Message Signatures, RFC 9421, in the <c>meep-request</c> namespace), and its credential must hold
/// <c>meep.daemon.observe</c>, <c>.inject</c> or <c>.control</c> for what it asks. The verification is a genuine
/// <see cref="VerifiedMessage"/> that a message the client injects descends from, so the client can only make a
/// pipeline do what its own credential allows.
/// </summary>
/// <param name="trust">The daemon's trust store.</param>
/// <param name="meepNames">The names the daemon answers to besides this machine's own (<c>meep-names</c>, Q282).</param>
public sealed class ClientGate(TrustStoreSource trust, IReadOnlyList<string> meepNames)
{
    // What the daemon's clients' requests are checked against: the store's definitions, with no directives, and every
    // kind of proof but bearer, which a client can't use.
    private static readonly ProofSet s_proven = ProofSet.Of([Proof.RequestSignature, Proof.Connection, Proof.Tls]);
    private readonly Gatekeeper _keeper = new(() => new PipelineOptions { Trust = trust, MeepFolder = null });

    /// <summary>What a client's verification records as emitting it.</summary>
    public static ModuleInfo Emitter { get; } = new(0, "Client", "Client");

    /// <summary>The trust store it checks against.</summary>
    public TrustStoreSource Trust => trust;

    /// <summary>
    /// Verifies the credential a request presents (<c>Meep-Credential</c>) and the request's signature, which must be
    /// over its method, authority and address (and its body's digest, if it has one), made within the last minute, with
    /// a nonce not seen before, for one of this machine's names or <c>meep-names</c>. Never throws for a bad request:
    /// the result says every reason it failed.
    /// </summary>
    public VerifiedMessage Verify(IHttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var verified = Check(request);
        verified.EmittedBy = Emitter;
        return verified;
    }

    private VerifiedMessage Check(IHttpRequest request)
    {
        var text = request.Headers.FirstOrDefault(h => string.Equals(h.Key, "Meep-Credential", StringComparison.OrdinalIgnoreCase)).Value;
        if (string.IsNullOrWhiteSpace(text))
            return Verification.Unchecked((Message)request, VerificationKind.Credential, VerificationFailureCode.Malformed, "The request has no Meep-Credential header.");
        Credential credential;
        try
        {
            credential = SecurityText.Read<Credential>(text);
        }
        catch (FormatException exception)
        {
            return Verification.Unchecked((Message)request, VerificationKind.Credential, VerificationFailureCode.Malformed, exception.Message);
        }
        if (trust.Current is not { } store)
            return Verification.Unchecked(credential, VerificationKind.Credential, VerificationFailureCode.UnknownAuthority, Meep2.Runtime.Trust.NoStore);
        var verification = new Verification(credential, VerificationKind.Credential, store, DateTime.UtcNow) { HostNames = meepNames };
        CredentialCheck.Check(verification, credential, (Message)request);
        if (RequestSignature.IsSigned(request))
            RequestSignature.Check(verification, credential, request, new VerifyParameters());
        else
            verification.Fail(VerificationFailureCode.NoProofOfPossession, $"The request isn't signed, so nothing proves it was sent by whoever holds {credential.KeyId}'s key. Sign it with Signature-Input and Signature (RFC 9421).");
        return verification.ToMessage();
    }

    /// <summary>
    /// A challenge for a WebSocket opened without a signed upgrade, to send as
    /// <see cref="ConnectionChallenge.ChallengeLine"/> (Q326). It can be answered once, within a minute.
    /// </summary>
    public string Challenge() => Challenges.Issue();

    /// <summary>Forgets a challenge that won't be answered.</summary>
    public void ForgetChallenge(string nonce) => Challenges.Forget(nonce);

    /// <summary>
    /// Verifies a client's answer to <paramref name="nonce"/>, as <c>Verify</c> checks a Listen's connection: the
    /// credential it presents, and its signature over the challenge, the address it connected to and, under TLS,
    /// <paramref name="binding"/>, the daemon's own certificate. Uses up the challenge. Never throws for a bad answer.
    /// </summary>
    public VerifiedMessage VerifyAnswer(string nonce, string answer, string? binding)
    {
        ArgumentNullException.ThrowIfNull(nonce);
        ArgumentNullException.ThrowIfNull(answer);
        var verified = CheckAnswer(nonce, answer, binding);
        verified.EmittedBy = Emitter;
        return verified;
    }

    private VerifiedMessage CheckAnswer(string nonce, string answer, string? binding)
    {
        ConnectionProof proof;
        try
        {
            proof = ConnectionProof.From(nonce, answer, binding, encrypted: binding is not null);
        }
        catch (FormatException exception)
        {
            Challenges.Forget(nonce);
            return Verification.Unchecked(new UnreadAnswer(answer), VerificationKind.Credential, VerificationFailureCode.Malformed, exception.Message);
        }
        return CheckProof(proof, audience: null);
    }

    /// <summary>
    /// Verifies a proof another daemon made of who it is, as <see cref="VerifyAnswer"/> does an answer: its credential,
    /// and its signature over the challenge, the address and the binding. The address must be for one of this machine's
    /// names, or for <paramref name="audience"/> if it's given, as when the address is the other daemon's own. Never
    /// throws for a bad proof.
    /// </summary>
    public VerifiedMessage VerifyProof(ConnectionProof proof, string? audience = null)
    {
        ArgumentNullException.ThrowIfNull(proof);
        var verified = CheckProof(proof, audience);
        verified.EmittedBy = Emitter;
        return verified;
    }

    private VerifiedMessage CheckProof(ConnectionProof proof, string? audience)
    {
        if (trust.Current is not { } store)
            return Verification.Unchecked(proof.Credential, VerificationKind.Credential, VerificationFailureCode.UnknownAuthority, Meep2.Runtime.Trust.NoStore);
        var verification = new Verification(proof.Credential, VerificationKind.Credential, store, DateTime.UtcNow) { HostNames = meepNames };
        CredentialCheck.Check(verification, proof.Credential, proof);
        ConnectionCheck.Check(verification, proof.Credential, proof, new VerifyParameters { Audience = audience });
        return verification.ToMessage();
    }

    /// <summary>
    /// Why a credential, as a request's <c>Meep-Credential</c> has it, wouldn't verify whatever its request proved, or
    /// null if it would: its authority, signature, dates, critical options and revocation (Q329). The daemon asks
    /// before reading a request's body, so a stranger can't make it read a large one; the signature, which covers the
    /// body, is checked after.
    /// </summary>
    public IReadOnlyList<string>? WhyNotAdmitted(string credentialText)
    {
        ArgumentNullException.ThrowIfNull(credentialText);
        Credential credential;
        try
        {
            credential = SecurityText.Read<Credential>(credentialText);
        }
        catch (FormatException exception)
        {
            return [$"{VerificationFailureCode.Malformed}: {exception.Message}"];
        }
        if (trust.Current is not { } store)
            return [$"{VerificationFailureCode.UnknownAuthority}: {Meep2.Runtime.Trust.NoStore}"];
        var verification = new Verification(credential, VerificationKind.Credential, store, DateTime.UtcNow);
        CredentialCheck.Check(verification, credential, credential);
        return verification.Failed ? [.. verification.Failures.Select(f => $"{f.Code}: {f.Reason}")] : null;
    }

    /// <summary>
    /// Verifies a client certificate a TLS handshake proved its peer holds, as <c>Verify.Certificate</c> would: a chain
    /// to a root in the trust store, every certificate in date, allowed to identify a client, and not revoked. For the
    /// daemon's <c>client-certificate=</c>, which admits only clients whose certificate passes.
    /// </summary>
    /// <param name="certificate">The client's certificate.</param>
    /// <param name="intermediates">The intermediate certificates it sent, nearest first.</param>
    public VerifiedMessage VerifyCertificate(System.Security.Cryptography.X509Certificates.X509Certificate2 certificate, IEnumerable<System.Security.Cryptography.X509Certificates.X509Certificate2> intermediates)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        ArgumentNullException.ThrowIfNull(intermediates);
        var presented = Certificate.FromDer(certificate.RawData, intermediates.Select(i => (ReadOnlyMemory<byte>)i.RawData)).MarkProvenByTls();
        if (trust.Current is not { } store)
            return Verification.Unchecked(presented, VerificationKind.Certificate, VerificationFailureCode.UntrustedRoot, Meep2.Runtime.Trust.NoStore);
        var verification = new Verification(presented, VerificationKind.Certificate, store, DateTime.UtcNow) { HostNames = meepNames, Proof = Proof.Tls };
        CertificateCheck.Check(verification, presented, CertificateUsage.Client);
        var verified = verification.ToMessage();
        verified.EmittedBy = Emitter;
        return verified;
    }

    /// <summary>
    /// Why a client's verification doesn't hold <paramref name="permission"/>, such as <c>meep.daemon.control</c>, as a
    /// gate would decide, or null if it does: the store's definition of it applies, with its authorities and
    /// requirements, and a revocation since the verification counts.
    /// </summary>
    public string? WhyNot(VerifiedMessage client, string permission)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (!client.IsGenuine || !ReferenceEquals(client.EmittedBy, Emitter))
            return "That isn't a verification this daemon made of a client.";
        if (!client.Success)
            return string.Join(" ", client.Failures.Select(f => f.Reason));
        return _keeper.WhyNot(client, PermissionName.Parse(permission), null, s_proven);
    }

    /// <summary>
    /// What a pipeline the client starts may hold: Meep's own permissions for pipelines that the client's credential
    /// holds, as a gate finds them. The pipeline then holds no more than these (<see cref="PipelineOptions.Starter"/>).
    /// </summary>
    public PipelineStarter StarterOf(VerifiedMessage client)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (client.Subject is not Credential credential)
            throw new ArgumentException("Only a verified credential can start a pipeline as a client.", nameof(client));
        var held = client.Permissions
            .Where(p => MeepPermissions.ForPipelines.Any(m => m.Name == p.Name) && WhyNot(client, p.ToString()) is null)
            .ToList();
        return new PipelineStarter(credential, held);
    }

    /// <summary>
    /// Whether every one of Meep's permissions for pipelines that <paramref name="pipeline"/>'s own credential holds,
    /// the client holds too, or else which it doesn't: a client may change a running pipeline only if it couldn't gain
    /// anything by doing so.
    /// </summary>
    public string? WhyNotAll(VerifiedMessage client, Pipeline pipeline)
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        var missing = pipeline.Credential.Permissions
            .Where(p => WhyNot(client, p.ToString()) is not null)
            .Select(p => p.ToString())
            .ToList();
        return missing.Count == 0 ? null : $"the pipeline holds {string.Join(", ", missing)}, which your credential doesn't";
    }

    // An answer to a challenge that couldn't be read, as what failed to verify.
    private sealed record UnreadAnswer(string Text) : Message, IHasText;
}
