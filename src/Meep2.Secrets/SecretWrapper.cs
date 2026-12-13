namespace Meep2.Secrets;

/// <summary>How a new vault's master key is kept.</summary>
public enum SecretWrapper
{
    /// <summary>The platform's store where there is one, and a passphrase otherwise: Keychain on macOS, passphrase elsewhere for now.</summary>
    Auto,

    /// <summary>The macOS Keychain. Only macOS.</summary>
    Keychain,

    /// <summary>A passphrase, derived with PBKDF2. Works everywhere, and is the fallback for a headless machine.</summary>
    Passphrase,
}
