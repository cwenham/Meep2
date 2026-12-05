namespace Meep2.SDK.Security;

/// <summary>
/// Signs a recording's segments, and says with which key: <c>Record sign=true</c> signs with this machine's authority
/// key, as an SSH signature in the <see cref="Namespace"/> namespace (record-replay.md, Q436).
/// </summary>
public interface IRecordingSigner
{
    /// <summary>The namespace recordings are signed in, which an authority must be trusted for to vouch for one.</summary>
    const string Namespace = "meep-recording";

    /// <summary>The public key, in OpenSSH's form, written in the header so a reader knows what to check against.</summary>
    string PublicKey { get; }

    /// <summary>An SSH signature over <paramref name="data"/>, in its binary form.</summary>
    byte[] Sign(ReadOnlySpan<byte> data);
}
