using Meep2.SDK.Security;
using Meep2.Security;

namespace Meep2.Codec;

/// <summary>
/// Checks a signed recording's signatures (Q436): each segment and closing block of a run whose header names a key must
/// carry an SSH signature, in the <c>meep-recording</c> namespace, by that key, over what <see cref="RecordingFile.Signed"/>
/// hashes, which takes in the header. A run whose header names no key must carry none. Whether the key is one this
/// machine trusts is for whoever replays it.
/// </summary>
internal static class RecordingSignature
{
    /// <summary>The key a run's header says its segments are signed with, or null if they aren't.</summary>
    /// <exception cref="RecordingFormatException">The header names a key that can't be read.</exception>
    public static PublicKey? KeyOf(RecordingHeader header)
    {
        if (header.SigningKey is not { } text)
            return null;
        try
        {
            return PublicKey.Parse("the recording's signer", text);
        }
        catch (FormatException exception)
        {
            throw new RecordingFormatException($"The recording's header names a signing key that can't be read: {exception.Message}", exception);
        }
    }

    /// <summary>
    /// Why a block's signature doesn't hold, finishing a sentence that starts with what the block is, or null if it does.
    /// </summary>
    /// <param name="key">The key its run's header names, or null if the run isn't signed.</param>
    /// <param name="signature">Its signature, or null if it has none.</param>
    /// <param name="signed">What the signature is over.</param>
    public static string? WhyNot(PublicKey? key, byte[]? signature, byte[] signed)
    {
        if (key is null)
            return signature is null ? null : "is signed, but its header names no key to check it with";
        if (signature is null)
            return "isn't signed, though its header says the recording is: it's been tampered with";
        SshSignature parsed;
        try
        {
            parsed = SshSignature.FromBinary(signature);
        }
        catch (FormatException exception)
        {
            return $"has a signature that can't be read: {exception.Message}";
        }
        if (parsed.Namespace != IRecordingSigner.Namespace)
            return $"is signed for {parsed.Namespace}, not {IRecordingSigner.Namespace}";
        if (!parsed.Key.SameKeyAs(key))
            return $"is signed with {parsed.Key.Fingerprint}, not the key its header names, {key.Fingerprint}";
        return parsed.Verifies(signed) ? null : "doesn't match its signature: it's been changed since it was signed";
    }
}
