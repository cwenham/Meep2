using Meep2.SDK.Secrets;
using Meep2.SDK.Security;

namespace Meep2.Secrets;

/// <summary>
/// Who is asking for a secret, as the allow-list matches it (Q674): a pipeline and who vouches for it, a plugin and who
/// signed it, or both.
/// </summary>
/// <param name="Pipeline">The pipeline's name, such as <c>newsletter</c>, or null when no pipeline is asking.</param>
/// <param name="Plugin">The plugin's name, such as <c>Meep.Agents</c>, or null when no plugin is asking.</param>
public readonly record struct SecretUse(string? Pipeline = null, string? Plugin = null)
{
    /// <summary>
    /// The key that vouches for the pipeline, as in <c>SHA256:…</c>: the key that signed it, or else the daemon client's
    /// that started it. Null when the owner vouches for it.
    /// </summary>
    public string? PipelineKey { get; init; }

    /// <summary>Whether nobody vouches for the pipeline, so no <c>pipeline:</c> or <c>signer:</c> entry matches it.</summary>
    public bool Unvouched { get; init; }

    /// <summary>
    /// The key that signed the plugin, as in <c>SHA256:…</c>, or null if no trusted key did, so no <c>plugin:</c> entry
    /// matches it. One of Meep's own tools, such as <c>meep-mcp</c>, has <see cref="MeepItself"/>.
    /// </summary>
    public string? PluginKey { get; init; }

    /// <summary>The <see cref="PluginKey"/> of one of Meep's own tools, which comes with Meep rather than being signed.</summary>
    public const string MeepItself = "meep";

    /// <summary>One of Meep's own tools, such as <c>meep-mcp</c>, which <c>plugin:</c> entries name like a plugin.</summary>
    public static SecretUse Tool(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return new SecretUse(Plugin: name) { PluginKey = MeepItself };
    }

    /// <summary>Who is asking, as the host that runs the pipeline says.</summary>
    public static SecretUse Of(SecretAsker asker)
    {
        ArgumentNullException.ThrowIfNull(asker);
        var credential = asker.Credential;
        return new SecretUse(asker.Pipeline, asker.Plugin)
        {
            Unvouched = credential.Vouch == PipelineVouch.Nobody,
            // A signed pipeline is its signer's, even when a client started it: the signer vouches for what it does.
            PipelineKey = credential.Vouch == PipelineVouch.Signer ? credential.KeyFingerprint : credential.StarterFingerprint,
            PluginKey = asker.PluginKey,
        };
    }

    /// <summary>
    /// The allow-list entry that would let exactly this pipeline, or failing that this plugin, read a secret, as in
    /// <c>pipeline:newsletter</c> or <c>pipeline:newsletter@SHA256:…</c>; null if no entry but <c>*</c> could.
    /// </summary>
    public string? Entry()
    {
        if (Pipeline is { Length: > 0 } pipeline && !Unvouched)
            return PipelineKey is null ? $"pipeline:{pipeline}" : $"pipeline:{pipeline}@{PipelineKey}";
        if (Plugin is { Length: > 0 } plugin && PluginKey is not null)
            return $"plugin:{plugin}";
        return null;
    }

    /// <summary>
    /// The <c>meep secrets allow</c> arguments that add <see cref="Entry"/>, as in <c>--pipeline newsletter --by
    /// SHA256:…</c>; null if there's no such entry.
    /// </summary>
    public string? AllowArguments()
    {
        if (Pipeline is { Length: > 0 } pipeline && !Unvouched)
            return PipelineKey is null ? $"--pipeline {pipeline}" : $"--pipeline {pipeline} --by {PipelineKey}";
        if (Plugin is { Length: > 0 } plugin && PluginKey is not null)
            return $"--plugin {plugin}";
        return null;
    }
}
