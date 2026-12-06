using Meep2.SDK.Security;
using Meep2.Runtime.Internal;
using Meep2.Security;

namespace Meep2.Runtime.Verifying;

/// <summary>
/// Proof that whoever opened a connection holds its credential's key: their answer to the Listen's challenge (Q253), an
/// SSH signature in the <c>meep-connection</c> namespace over the challenge, the address they connected to, and under
/// TLS the server's certificate. The challenge was issued by this process and answered once, which the proof's being
/// genuine shows, so it can't be replayed.
/// </summary>
internal static class ConnectionCheck
{
    /// <summary>
    /// Checks the proof against <paramref name="credential"/>'s key, adding what it finds to <paramref name="verification"/>,
    /// and marks the proof as <see cref="Proof.Connection"/> if it's good.
    /// </summary>
    public static void Check(Verification verification, Credential credential, ConnectionProof proof, VerifyParameters parameters)
    {
        if (WhyNot(credential, proof) is { } problem)
        {
            verification.Fail(problem.Code, problem.Reason);
            return;
        }
        if (!Uri.TryCreate(proof.Address, UriKind.Absolute, out var address) || address.Scheme is not ("ws" or "wss" or "tcp" or "meep"))
        {
            verification.Fail(VerificationFailureCode.NoProofOfPossession, $"The address its answer was made for, {proof.Address}, isn't a ws://, wss://, tcp:// or meep:// address.");
            return;
        }
        if (Audience.WhyNot(address, parameters.Audience, verification.HostNames) is { } wrong)
        {
            verification.Fail(VerificationFailureCode.WrongAudience, wrong.Replace("Its signature is for", "Its answer to the challenge is for", StringComparison.Ordinal));
            return;
        }
        verification.Proof = Proof.Connection;
        if (!proof.Encrypted)
            verification.Note($"{credential.KeyId} proved they hold the key when the connection opened, but the connection isn't encrypted, so someone in the middle could have taken it over after that.");
    }

    // Why the signature doesn't prove possession, or null if it does. Checked once for each proof, since every message
    // from the connection carries the same one.
    private static VerificationFailure? WhyNot(Credential credential, ConnectionProof proof)
    {
        lock (proof)
        {
            if (!proof.SignatureChecked)
            {
                proof.SignatureProblem = WhyNotSigned(proof);
                proof.SignatureChecked = true;
            }
        }
        if (proof.SignatureProblem is { } problem)
            return new VerificationFailure(problem.StartsWith("Its answer was made with", StringComparison.Ordinal) ? VerificationFailureCode.NoProofOfPossession : VerificationFailureCode.BadSignature, problem);
        return credential.Key.Span.SequenceEqual(proof.Credential.Key.Span)
            ? null
            : new VerificationFailure(VerificationFailureCode.NoProofOfPossession, $"The connection was proven with {proof.Credential.KeyFingerprint}, which isn't {credential.KeyId}'s key, {credential.KeyFingerprint}.");
    }

    private static string? WhyNotSigned(ConnectionProof proof)
    {
        SshSignature signature;
        try
        {
            signature = SshSignature.FromBinary(proof.Signature.Span);
        }
        catch (FormatException exception)
        {
            return $"Its answer to the challenge isn't an SSH signature: {exception.Message}.";
        }
        if (signature.Namespace != ConnectionChallenge.Namespace)
            return $"Its answer to the challenge is signed for {signature.Namespace}, not {ConnectionChallenge.Namespace}.";
        if (!signature.Key.Blob.AsSpan().SequenceEqual(proof.Credential.Key.Span))
            return $"Its answer was made with {signature.Key.Fingerprint}, which isn't the credential's key, {proof.Credential.KeyFingerprint}.";
        if (!signature.Verifies(ConnectionChallenge.SignedData(proof.Nonce, proof.Address, proof.Binding)))
        {
            return proof.Binding is null
                ? "Its answer to the challenge isn't good: it isn't a signature of this challenge and address, or another key made it."
                : "Its answer to the challenge isn't good: it isn't a signature of this challenge, address and server certificate, or another key made it. If the client saw another certificate, something in the middle may have presented it.";
        }
        return null;
    }
}

/// <summary>Where Verify finds the names its host answers to besides its own (Q282).</summary>
internal static class HostNames
{
    /// <summary>The daemon's <c>meep-names</c>, or none.</summary>
    public static IReadOnlyList<string> Of(SDK.Modules.ModuleContext context) => (context as IPipelineContext)?.Options.MeepNames ?? [];
}
