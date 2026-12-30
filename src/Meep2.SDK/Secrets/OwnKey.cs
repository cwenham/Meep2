namespace Meep2.SDK.Secrets;

/// <summary>
/// A key a module has for its own use, which Meep makes and keeps in the vault, so nobody has to make one or name one:
/// for keeping something in a file that the file alone shouldn't show, as a classification tree keeps its words
/// (sensitivity.md, Q935). <see cref="Modules.ModuleContext.OwnKeyAsync"/> gives it.
/// </summary>
/// <remarks>
/// It's the same each time for the same plugin and purpose, on the same vault, and it stays the same when
/// <c>meep secrets rotate</c> changes the vault's own key. Another plugin, another purpose or another machine's vault has
/// another one. If the vault is lost, so is the key.
/// </remarks>
public sealed class OwnKey
{
    /// <summary>A key's length, in bytes.</summary>
    public const int Size = 32;

    private readonly byte[] _bytes;

    /// <summary>A key with these bytes, <see cref="Size"/> of them, which are copied.</summary>
    public OwnKey(ReadOnlySpan<byte> bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(bytes.Length, Size);
        _bytes = bytes.ToArray();
    }

    private OwnKey() => _bytes = [];

    /// <summary>What there is where there's no vault to keep a key in.</summary>
    public static OwnKey None { get; } = new();

    /// <summary>Whether there's no key, because there's no vault.</summary>
    public bool IsNone => _bytes.Length == 0;

    /// <summary>The key. Empty for <see cref="None"/>.</summary>
    public ReadOnlySpan<byte> Bytes => _bytes;
}
