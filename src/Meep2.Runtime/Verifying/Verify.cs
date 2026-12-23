using Meep2.Runtime.Internal;
using Meep2.Runtime.Verifying;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;
using Meep2.Security;

namespace Meep2.Runtime;

/// <summary>
/// What Verify's inflections share: each works out one <see cref="VerifiedMessage"/> for a message, and this emits it.
/// </summary>
public abstract class VerifyInflection(VerifyParameters parameters) : AInflection<Message>
{
    /// <summary>What to verify, and how.</summary>
    protected VerifyParameters Parameters { get; } = parameters;

    /// <summary>Reads the subject and makes the result, saying whether it passed and why not. A failure is a result, not an error.</summary>
    protected abstract VerifiedMessage Verify(Message message, ModuleContext context);

    /// <inheritdoc/>
    protected sealed override ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken)
    {
        context.Emit(Verify(message, context));
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Verify's credential inflection: checks an SSH certificate against the trust store (its authority, signature, dates,
/// revocation and the grants that apply to it) and that whoever presented it holds its key, and emits a
/// <see cref="VerifiedMessage"/> saying whether it passed and the permissions it established. In Meeplang:
/// <c>Verify from=msg.Headers["Meep-Credential"]</c>.
/// </summary>
/// <remarks>
/// <para>
/// A failed check is a result, not an error: the message emitted says every reason it didn't pass, so a pipeline can
/// answer a 401. It takes whatever isn't a certificate or a permission, and says so if it can't read a credential from it.
/// </para>
/// <para>
/// Proof of possession (Q253): a request signed with the credential's key (<c>Signature-Input</c> and <c>Signature</c>,
/// RFC 9421), an answer to the challenge of the connection the message came on (a Listen's <c>challenge=</c>), or with
/// <c>bearer=true</c>, a credential whose issuer allows it to be used without proof
/// (<c>permit-bearer@meep</c>). Otherwise it fails with <c>NoProofOfPossession</c>.
/// </para>
/// </remarks>
[Verb("Verify", Inflection = "Credential")]
[Emits(typeof(VerifiedMessage))]
[ChosenForEachMessage]
public sealed class VerifyCredential(VerifyParameters parameters) : VerifyInflection(parameters), IChosenByParameters<VerifyParameters>
{
    /// <summary>Takes anything that isn't a certificate or a permission.</summary>
    public static string? WhyNot(VerifyParameters parameters, Message message) =>
        VerifySubject.KindOf(parameters, message) == VerificationKind.Credential ? null : "takes credentials";

    /// <inheritdoc/>
    protected override VerifiedMessage Verify(Message message, ModuleContext context)
    {
        var read = VerifySubject.Read<Credential>(Parameters, message);
        if (read.Subject is not { } credential)
            return Verification.Unchecked(message, VerificationKind.Credential, VerificationFailureCode.Malformed, read.Problem!);
        if (Trust.Of(context) is not { } store)
            return Verification.Unchecked(credential, VerificationKind.Credential, VerificationFailureCode.UnknownAuthority, Trust.NoStore);

        var verification = new Verification(credential, VerificationKind.Credential, store, VerifyTime.Now(context)) { HostNames = HostNames.Of(context) };
        CredentialCheck.Check(verification, credential, message);
        if (Proven.ConnectionOf(message, credential) is { } connection)
        {
            ConnectionCheck.Check(verification, credential, connection, Parameters);
        }
        else if (Ancestry.Of(message).OfType<IHttpRequest>().FirstOrDefault() is { } request && RequestSignature.IsSigned(request))
        {
            RequestSignature.Check(verification, credential, request, Parameters);
        }
        else if (Parameters.Bearer && credential.PermitsBearer)
        {
            verification.Proof = Proof.Bearer;
        }
        else
        {
            verification.Fail(VerificationFailureCode.NoProofOfPossession, Parameters.Bearer
                ? $"Nothing proves whoever presented {credential.KeyId}'s credential holds its key, and its issuer hasn't allowed it to be used without proof ({Credential.PermitBearerExtension})."
                : $"Nothing proves whoever presented {credential.KeyId}'s credential holds its key: there's no signature over the request, no answer to a connection's challenge, and this Verify doesn't take bearer credentials (bearer=true).");
        }
        return verification.ToMessage();
    }
}

/// <summary>
/// Verify's certificate inflection: builds a chain from an X.509 certificate to a root in the trust store, checks that
/// every certificate on it is in date, allowed to do what it does and not revoked by the store's CRLs, and emits a
/// <see cref="VerifiedMessage"/> saying whether it passed. In Meeplang: <c>Verify from=msg.Headers["X-Client-Cert"] bearer=true</c>.
/// </summary>
/// <remarks>
/// A certificate is proven by the TLS handshake that presented it (a Listen's <c>client-certificate=</c>), or, with <c>bearer=true</c>,
/// taken without proof. Otherwise it fails with <c>NoProofOfPossession</c>, after the chain has been checked.
/// </remarks>
[Verb("Verify", Inflection = "Certificate")]
[Emits(typeof(VerifiedMessage))]
[ChosenForEachMessage]
public sealed class VerifyCertificate(VerifyParameters parameters) : VerifyInflection(parameters), IChosenByParameters<VerifyParameters>
{
    /// <summary>Takes certificates, and PEM or base64 DER that <c>from=</c> or the message's text gives.</summary>
    public static string? WhyNot(VerifyParameters parameters, Message message) =>
        VerifySubject.KindOf(parameters, message) == VerificationKind.Certificate ? null : "takes certificates";

    /// <inheritdoc/>
    protected override VerifiedMessage Verify(Message message, ModuleContext context)
    {
        var read = VerifySubject.Read<Certificate>(Parameters, message);
        if (read.Subject is not { } certificate)
            return Verification.Unchecked(message, VerificationKind.Certificate, VerificationFailureCode.Malformed, read.Problem!);
        if (Trust.Of(context) is not { } store)
            return Verification.Unchecked(certificate, VerificationKind.Certificate, VerificationFailureCode.UntrustedRoot, Trust.NoStore);

        var verification = new Verification(certificate, VerificationKind.Certificate, store, VerifyTime.Now(context)) { HostNames = HostNames.Of(context) };
        CertificateCheck.Check(verification, certificate, Parameters.Usage);
        if (certificate.ProvenByTls)
            verification.Proof = Proof.Tls;
        else if (Parameters.Bearer)
            verification.Proof = Proof.Bearer;
        else
            verification.Fail(VerificationFailureCode.NoProofOfPossession, $"Nothing proves whoever presented {certificate.Subject} holds its key: it didn't come from a TLS handshake, and this Verify doesn't take certificates without one (bearer=true).");
        return verification.ToMessage();
    }
}

/// <summary>
/// Verify's permission inflection: checks that a permission is well defined by the trust store's permissions, and, when
/// the message has verified credentials among its ancestors or <c>against=credentials</c> is written, that they meet
/// it, and emits a <see cref="VerifiedMessage"/> saying so (Q257). In Meeplang: <c>Verify from="ReadNotes"</c>.
/// </summary>
/// <remarks>
/// Well defined: it's defined, or narrows a definition, claims no looser requirements, and everything it refers to
/// exists. Met: every line of the message's family passes through a verified credential that holds it, conferred by
/// an authority it allows, with everything it requires. A permission met is the one permission the result establishes.
/// </remarks>
[Verb("Verify", Inflection = "Permission")]
[Emits(typeof(VerifiedMessage))]
[ChosenForEachMessage]
public sealed class VerifyPermission(VerifyParameters parameters) : VerifyInflection(parameters), IChosenByParameters<VerifyParameters>
{
    /// <summary>Takes permissions, and a permission's name or <c>#permission</c> line that <c>from=</c> or the message's text gives.</summary>
    public static string? WhyNot(VerifyParameters parameters, Message message) =>
        VerifySubject.KindOf(parameters, message) == VerificationKind.Permission ? null : "takes permissions";

    /// <inheritdoc/>
    protected override VerifiedMessage Verify(Message message, ModuleContext context)
    {
        var read = VerifySubject.Read<Permission>(Parameters, message);
        if (read.Subject is not { } permission)
            return Verification.Unchecked(message, VerificationKind.Permission, VerificationFailureCode.Malformed, read.Problem!);
        if (Trust.Of(context) is not { } store)
            return Verification.Unchecked(permission, VerificationKind.Permission, VerificationFailureCode.UnknownPermission, Trust.NoStore);
        // A name or #permission line written as text narrows the definition, as a pipeline's directive does: it keeps
        // the definition's authorities unless it names its own, and adds its requirements to the definition's. A
        // Permission message is checked as it stands, since it claims its own requirements.
        // The pipeline's own #permission directive narrows the definition first, as it does for the pipeline's gates.
        if (!read.IsMessage && store.Permissions.Find(permission.Name.Name) is { } definition)
            permission = Gatekeeper.Narrowed(definition, Directives.Of(context)).NarrowedBy(permission);

        var now = VerifyTime.Now(context);
        var verification = new Verification(permission, VerificationKind.Permission, store, now);
        foreach (var failure in store.Permissions.Check(permission))
            verification.Fail(failure.Code, failure.Reason);
        var met = Parameters.Against == PermissionAgainst.Credentials
            || (Parameters.Against == PermissionAgainst.Auto && PermissionLines.HasCredentials(message));
        if (met && store.Permissions.Find(permission.Name.Name) is not null
            && new PermissionLines(store, now, context.OwnCredential as VerifiedMessage).WhyNotMet(message, permission) is { } missing)
            verification.Fail(VerificationFailureCode.MissingRequirement, missing);
        if (met)
            verification.Establish(permission.Name);
        return verification.ToMessage();
    }
}

/// <summary>Where Verify finds its pipeline's own <c>#permission</c> directives.</summary>
internal static class Directives
{
    /// <summary>The directives, or none.</summary>
    public static IReadOnlyList<Permission> Of(ModuleContext context) => (context as IPipelineContext)?.Options.Permissions ?? [];
}

/// <summary>The moment Verify checks dates at.</summary>
internal static class VerifyTime
{
    /// <summary>Now on the pipeline's <see cref="PipelineOptions.VerifyTime"/>, which is the system's unless a replay set it (Q436).</summary>
    public static DateTime Now(ModuleContext context) =>
        ((context as IPipelineContext)?.Options.VerifyTime ?? TimeProvider.System).GetUtcNow().UtcDateTime;
}

/// <summary>Where Verify finds its pipeline's trust store.</summary>
internal static class Trust
{
    /// <summary>The reason given when there's none.</summary>
    public const string NoStore = "There's no trust store to check against: this pipeline wasn't given one, or it can't be read.";

    /// <summary>The reason given when there's a store that can't be read, for every permission, Meep's own included.</summary>
    public const string Unreadable = "This machine's trust store can't be read, and it might narrow this permission, so nothing holds it until the store can be read. Meep's log says why.";

    /// <summary>The trust store as it is now, or null if there's none.</summary>
    public static TrustStore? Of(ModuleContext context) => SourceOf(context)?.Current;

    /// <summary>Where the pipeline gets its trust store, for verbs that change it and read it again, or null if it has none.</summary>
    public static TrustStoreSource? SourceOf(ModuleContext context) => (context as IPipelineContext)?.Options.Trust;
}
