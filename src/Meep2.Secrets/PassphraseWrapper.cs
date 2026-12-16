using System.Security.Cryptography;
using System.Text;

namespace Meep2.Secrets;

/// <summary>
/// The passphrase wrapper: PBKDF2-SHA256 turns the passphrase into a key, and AES-256-GCM wraps the master key with it.
/// </summary>
/// <remarks>
/// The passphrase is never stored. The salt and the wrapped master key are in the vault file, so the same passphrase
/// on the same machine opens it. A new salt and nonce are made for every wrap.
/// </remarks>
internal static class PassphraseWrapper
{
    /// <summary>The wrapper's <see cref="VaultWrapper.Kind"/>.</summary>
    public const string Kind = "passphrase";

    /// <summary>The derivation's <see cref="VaultWrapper.Kdf"/>.</summary>
    public const string Kdf = "pbkdf2-sha256";

    /// <summary>Wraps <paramref name="masterKey"/> with a key derived from <paramref name="passphrase"/>.</summary>
    public static VaultWrapper Wrap(string passphrase, ReadOnlySpan<byte> masterKey, string vaultId, int iterations)
    {
        if (iterations < 1)
            throw new ArgumentOutOfRangeException(nameof(iterations), "A passphrase needs at least one PBKDF2 round.");
        var salt = VaultCrypto.RandomBytes(16);
        var key = Derive(passphrase, salt, iterations);
        try
        {
            var sealedBytes = VaultCrypto.Seal(key, masterKey, Aad(vaultId));
            var wrapped = new byte[sealedBytes.Ciphertext.Length + sealedBytes.Tag.Length];
            sealedBytes.Ciphertext.CopyTo(wrapped, 0);
            sealedBytes.Tag.CopyTo(wrapped, sealedBytes.Ciphertext.Length);
            return new VaultWrapper
            {
                Kind = Kind,
                Kdf = Kdf,
                Iterations = iterations,
                Salt = VaultCrypto.Base64(salt),
                Nonce = VaultCrypto.Base64(sealedBytes.Nonce),
                Wrapped = VaultCrypto.Base64(wrapped),
            };
        }
        finally
        {
            VaultCrypto.Zero(key);
        }
    }

    /// <summary>Unwraps the master key, or throws <see cref="SecretStoreException"/> if the passphrase is wrong.</summary>
    public static byte[] Unwrap(VaultWrapper wrapper, string passphrase, string vaultId)
    {
        if (wrapper.Kdf != Kdf)
            throw new SecretStoreException($"The vault uses {wrapper.Kdf}, which this Meep doesn't know.");
        if (wrapper.Iterations < 1)
            throw new SecretStoreException("The vault's passphrase record is damaged: it has no rounds.");
        byte[] salt;
        byte[] nonce;
        byte[] sealedBytes;
        try
        {
            salt = VaultCrypto.FromBase64(wrapper.Salt);
            nonce = VaultCrypto.FromBase64(wrapper.Nonce);
            sealedBytes = VaultCrypto.FromBase64(wrapper.Wrapped);
        }
        catch (FormatException exception)
        {
            throw new SecretStoreException("The vault's passphrase record is damaged.", exception);
        }
        if (sealedBytes.Length <= VaultCrypto.TagSize)
            throw new SecretStoreException("The vault's passphrase record is damaged: the wrapped key is too short.");

        var key = Derive(passphrase, salt, wrapper.Iterations);
        try
        {
            var ciphertext = sealedBytes.AsSpan(0, sealedBytes.Length - VaultCrypto.TagSize);
            var tag = sealedBytes.AsSpan(sealedBytes.Length - VaultCrypto.TagSize);
            return VaultCrypto.Open(key, nonce, ciphertext, tag, Aad(vaultId));
        }
        catch (Exception exception) when (exception is CryptographicException or ArgumentException)
        {
            throw new SecretWrongPassphraseException("That passphrase doesn't open the vault.", exception);
        }
        finally
        {
            VaultCrypto.Zero(key);
        }
    }

    private static byte[] Derive(string passphrase, byte[] salt, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(passphrase, salt, iterations, HashAlgorithmName.SHA256, VaultCrypto.KeySize);

    private static byte[] Aad(string vaultId) => Encoding.UTF8.GetBytes("meep-vault:" + vaultId);
}
