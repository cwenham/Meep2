using Meep2.SDK.Modules;
using Meep2.SDK.Security;

namespace Meep2.SDK.Secrets;

/// <summary>
/// Who is asking the vault for a secret, as the host running the pipeline knows it: the module, its pipeline and who
/// vouches for that pipeline, and the plugin the module comes from. The host gives this to its vault, which checks the
/// secret's allow-list against it (Q674) and, in an interactive run, asks the person about it (Q675). Modules never
/// make one.
/// </summary>
/// <param name="Pipeline">The pipeline's name.</param>
/// <param name="Credential">The pipeline's own credential: who vouches for it.</param>
/// <param name="Module">The module reading the secret, as the person sees it.</param>
public sealed record SecretAsker(string Pipeline, PipelineCredential Credential, ModuleInfo Module)
{
    /// <summary>The plugin the module comes from, by its assembly's name, or null for one of Meep's own.</summary>
    public string? Plugin { get; init; }

    /// <summary>
    /// The SHA-256 fingerprint of the trusted key that signed the plugin, as in <c>SHA256:…</c>, or null if no trusted key
    /// did: one developer mode let in, one its line trusts by a pinned SHA-256, or one of Meep's own.
    /// </summary>
    public string? PluginKey { get; init; }
}
