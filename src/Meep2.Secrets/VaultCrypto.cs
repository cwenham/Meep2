using System.Security.Cryptography;
using System.Text;

namespace Meep2.Secrets;

/// <summary>
/// The vault's cryptography: HKDF for per-secret keys, AES-256-GCM for values, HMAC-SHA256 for metadata. Nothing here
/// writes a file; <see cref="SecretStore"/> does that.
/// </summary>
internal static class VaultCrypto
{
    /// <summary>The master key's and every derived key's length.</summary>
    public const int KeySize = 32;

    /// <summary>AES-GCM's nonce length.</summary>
    public const int NonceSize = 12;

    /// <summary>AES-GCM's tag length.</summary>
    public const int TagSize = 16;

    /// <summary>Fresh random bytes, from the operating system's generator.</summary>
    public static byte[] RandomBytes(int length) => RandomNumberGenerator.GetBytes(length);

    /// <summary>
    /// Derives a 32-byte key from <paramref name="master"/> for one purpose. The master key is read where it is, not
    /// copied, so the only copy to zero is the one the store holds.
    /// </summary>
    public static byte[] DeriveKey(ReadOnlySpan<byte> master, string info, ReadOnlySpan<byte> salt = default)
    {
        var key = new byte[KeySize];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, master, key, salt, Encoding.UTF8.GetBytes(info));
        return key;
    }

    /// <summary>Encrypts and authenticates <paramref name="plaintext"/> under <paramref name="key"/>.</summary>
    public static SealedBytes Seal(ReadOnlySpan<byte> key, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> aad)
    {
        var nonce = RandomBytes(NonceSize);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[TagSize];
        using (var aes = new AesGcm(key, TagSize))
            aes.Encrypt(nonce, plaintext, ciphertext, tag, aad);
        return new SealedBytes(nonce, ciphertext, tag);
    }

    /// <summary>Decrypts and checks <paramref name="ciphertext"/>; throws <see cref="CryptographicException"/> if it was changed.</summary>
    public static byte[] Open(ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> tag, ReadOnlySpan<byte> aad)
    {
        var plaintext = new byte[ciphertext.Length];
        using var aes = new AesGcm(key, TagSize);
        aes.Decrypt(nonce, ciphertext, tag, plaintext, aad);
        return plaintext;
    }

    /// <summary>An HMAC-SHA256 over metadata, as the bytes to compare.</summary>
    public static byte[] Mac(ReadOnlySpan<byte> key, ReadOnlySpan<byte> data) => HMACSHA256.HashData(key, data);

    /// <summary>Base64, as the vault file writes bytes.</summary>
    public static string Base64(ReadOnlySpan<byte> bytes) => Convert.ToBase64String(bytes);

    /// <summary>Base64 back to bytes.</summary>
    public static byte[] FromBase64(string text) => Convert.FromBase64String(text);

    /// <summary>Zeroes a key or a plaintext as soon as it's no longer needed.</summary>
    public static void Zero(byte[] bytes) => CryptographicOperations.ZeroMemory(bytes);
}

/// <summary>A sealed value: its nonce, ciphertext and tag, each kept apart in the vault file.</summary>
internal sealed record SealedBytes(byte[] Nonce, byte[] Ciphertext, byte[] Tag);
