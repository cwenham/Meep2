using System.Text;

namespace Meep2.SDK.Secrets;

/// <summary>
/// A secret's value while it's being used: bytes that are zeroed when it's disposed.
/// </summary>
/// <remarks>
/// <para>
/// The host gives a module one of these when it asks for a secret. Read <see cref="Bytes"/> when the value has to be
/// bytes, such as a key for a signature, or <see cref="Text"/> when it's a token or a password. Dispose it as soon as
/// the request that needs it is made, so the bytes don't stay in memory.
/// </para>
/// <para>
/// Disposing zeroes the bytes, but <see cref="Text"/> is a .NET string, which can't be zeroed: it stays in memory
/// until it's collected. Read it as late as possible, and don't keep it in a field or a message.
/// </para>
/// </remarks>
public abstract class SecretLease : IDisposable
{
    private string? _text;

    /// <summary>The value, as bytes. Empty once the lease has been disposed.</summary>
    public abstract ReadOnlyMemory<byte> Bytes { get; }

    /// <summary>The value, as UTF-8 text, read on first use.</summary>
    public string Text => _text ??= Encoding.UTF8.GetString(Bytes.Span);

    /// <summary>Zeroes the value and releases the lease. Does nothing if it's already disposed.</summary>
    public abstract void Dispose();
}
