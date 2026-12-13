using System.Security.Cryptography;

namespace Meep2.Secrets;

/// <summary>A secret's value, zeroed when it's disposed. The host makes one for each request that reads a secret.</summary>
internal sealed class VaultSecretLease(byte[] bytes) : Meep2.SDK.Secrets.SecretLease
{
    private byte[]? _bytes = bytes;

    /// <inheritdoc/>
    public override ReadOnlyMemory<byte> Bytes => _bytes ?? ReadOnlyMemory<byte>.Empty;

    /// <inheritdoc/>
    public override void Dispose()
    {
        if (Interlocked.Exchange(ref _bytes, null) is { } bytes)
            CryptographicOperations.ZeroMemory(bytes);
    }
}
