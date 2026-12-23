using Meep2.SDK.Messages;
using Meep2.SDK.Security;
using Meep2.Security;

namespace Meep2.Runtime.Verifying;

/// <summary>
/// Checks a credential again when a message that descends from its verification is read back from the pipeline's saved
/// state (state.md, Q416): against the trust store as it is now, so one expired or revoked since no longer counts, nor one
/// whose authority isn't trusted any more. Without this, whatever a message was trusted with would end at a restart.
/// </summary>
/// <remarks>
/// What can't be asked again is whether whoever presented the credential held its key: they aren't there. That it was
/// proven, and how, is taken from the saved state, as the state is this pipeline's own, just as it's believed about a
/// connection's proof. Only a verification of a credential that passed is checked again; any other stays as it was read,
/// which no gate counts.
/// </remarks>
internal static class SavedVerification
{
    /// <summary>A verification made now of what <paramref name="saved"/> verified, or null if it isn't one to check again.</summary>
    public static VerifiedMessage? Again(VerifiedMessage saved, TrustStore? store, DateTime now)
    {
        if (store is null || saved is not { WasGenuine: true, Success: true, Kind: VerificationKind.Credential, Subject: Credential credential })
            return null;
        var verification = new Verification(credential, VerificationKind.Credential, store, now);

        // The grants it relied on came with the message, so they're offered again, each to be checked like any other.
        CredentialCheck.Check(verification, credential, new Carrier { Parents = [.. saved.Grants] });
        verification.Proof = saved.Proof;
        return verification.ToMessage();
    }

    private sealed record Carrier : Message;
}
