namespace Meep2.Runtime;

/// <summary>
/// What the host's plugin loader knows about a plugin, found through the load context its assembly is in: for the
/// vault's allow-list, which names a plugin by its signer as well as its name (Q674).
/// </summary>
public interface IPluginOrigin
{
    /// <summary>
    /// The SHA-256 fingerprint of the trusted key that signed the plugin, as in <c>SHA256:…</c>, or null if none did.
    /// </summary>
    string? SignerKey { get; }
}
