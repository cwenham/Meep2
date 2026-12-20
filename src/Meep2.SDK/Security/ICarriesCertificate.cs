namespace Meep2.SDK.Security;

/// <summary>
/// A message that is, or carries, an X.509 certificate, such as a <see cref="Certificate"/> or an item from the Root
/// Certificates book, so verbs such as <c>Audit</c> can read it whatever kind of message it came as
/// (library-expansion.md, Q752).
/// </summary>
public interface ICarriesCertificate
{
    /// <summary>The certificate, as DER.</summary>
    ReadOnlyMemory<byte> Der { get; }

    /// <summary>Whether a list it came from says it's revoked. False unless the message knows.</summary>
    bool Revoked => false;
}
