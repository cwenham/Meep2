namespace Meep2.Secrets;

/// <summary>What an allow-list entry names.</summary>
public enum AllowKind
{
    /// <summary><c>*</c>: anyone holding <c>meep.secrets.read</c> for the secret.</summary>
    Anyone,

    /// <summary><c>pipeline:name</c>, or <c>pipeline:name@key</c>: a pipeline by its name and who vouches for it.</summary>
    Pipeline,

    /// <summary><c>signer:key</c>: any pipeline that key signed or started.</summary>
    Signer,

    /// <summary><c>plugin:name</c>, or <c>plugin:name@key</c>: a plugin by its name and who signed it.</summary>
    Plugin,
}

/// <summary>
/// One entry of a secret's allow-list (Q674), which names who vouches as well as a name, since a name alone is the
/// asker's own say-so:
/// <list type="bullet">
/// <item><c>*</c>: anyone holding <c>meep.secrets.read</c> for the secret.</item>
/// <item><c>pipeline:newsletter</c>: the pipeline of that name that the owner vouches for, their own file or text.</item>
/// <item><c>pipeline:newsletter@SHA256:…</c>: the pipeline of that name signed by that key, or started by a client with it.</item>
/// <item><c>signer:SHA256:…</c>: any pipeline that key signed or started.</item>
/// <item><c>plugin:Meep.Agents</c>: the plugin of that name, signed by a key you trust.</item>
/// <item><c>plugin:Meep.Agents@SHA256:…</c>: the plugin of that name, signed by that key.</item>
/// </list>
/// Names are matched ignoring case; keys exactly.
/// </summary>
/// <param name="Kind">What it names.</param>
/// <param name="Name">The pipeline's or plugin's name, or null for <c>*</c> and <c>signer:</c>.</param>
/// <param name="Key">The key's fingerprint, as in <c>SHA256:…</c>, or null when it names none.</param>
public sealed record AllowEntry(AllowKind Kind, string? Name = null, string? Key = null)
{
    private const string PipelinePrefix = "pipeline:";
    private const string PluginPrefix = "plugin:";
    private const string SignerPrefix = "signer:";
    private const string KeyPrefix = "SHA256:";

    /// <summary>Reads an entry, or throws <see cref="FormatException"/> saying how one is written.</summary>
    public static AllowEntry Parse(string text) =>
        TryParse(text, out var entry, out var why) ? entry : throw new FormatException(why);

    /// <summary>Reads an entry, or says why <paramref name="text"/> isn't one.</summary>
    public static bool TryParse(string? text, out AllowEntry entry, out string why)
    {
        entry = new AllowEntry(AllowKind.Anyone);
        why = "";
        text = text?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            why = "An allow entry can't be empty.";
            return false;
        }
        if (text == "*")
            return true;
        if (text.StartsWith(SignerPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var key = text[SignerPrefix.Length..];
            if (!IsKey(key))
            {
                why = $"\"{text}\" isn't an allow entry: signer: is followed by a key's fingerprint, as in signer:SHA256:….";
                return false;
            }
            entry = new AllowEntry(AllowKind.Signer, Key: key);
            return true;
        }
        var kind = text.StartsWith(PipelinePrefix, StringComparison.OrdinalIgnoreCase) ? AllowKind.Pipeline
            : text.StartsWith(PluginPrefix, StringComparison.OrdinalIgnoreCase) ? AllowKind.Plugin
            : AllowKind.Anyone;
        if (kind == AllowKind.Anyone)
        {
            why = $"\"{text}\" isn't an allow entry: write *, pipeline:<name>, plugin:<name> or signer:<key>, with @<key> after a name to name who vouches for it.";
            return false;
        }
        var rest = text[(kind == AllowKind.Pipeline ? PipelinePrefix : PluginPrefix).Length..];
        string? pinned = null;
        var at = rest.LastIndexOf('@');
        if (at >= 0)
        {
            pinned = rest[(at + 1)..];
            rest = rest[..at];
            if (!IsKey(pinned))
            {
                why = $"\"{text}\" isn't an allow entry: after @ comes a key's fingerprint, as in SHA256:….";
                return false;
            }
        }
        if (string.IsNullOrWhiteSpace(rest))
        {
            why = $"\"{text}\" isn't an allow entry: it names no {(kind == AllowKind.Pipeline ? "pipeline" : "plugin")}.";
            return false;
        }
        entry = new AllowEntry(kind, rest.Trim(), pinned);
        return true;
    }

    /// <summary>Whether <paramref name="text"/> is a key's fingerprint, as in <c>SHA256:…</c>.</summary>
    public static bool IsKey(string? text) =>
        text is { Length: > 7 } && text.StartsWith(KeyPrefix, StringComparison.Ordinal) && !text.Any(char.IsWhiteSpace);

    /// <summary>Whether this entry lets <paramref name="use"/> read the secret.</summary>
    public bool Matches(SecretUse use) => Kind switch
    {
        AllowKind.Anyone => true,
        AllowKind.Pipeline => use.Pipeline is { Length: > 0 } pipeline
            && !use.Unvouched
            && string.Equals(pipeline, Name, StringComparison.OrdinalIgnoreCase)
            && string.Equals(use.PipelineKey, Key, StringComparison.Ordinal),
        AllowKind.Signer => use.Pipeline is { Length: > 0 }
            && !use.Unvouched
            && string.Equals(use.PipelineKey, Key, StringComparison.Ordinal),
        AllowKind.Plugin => use.Plugin is { Length: > 0 } plugin
            && string.Equals(plugin, Name, StringComparison.OrdinalIgnoreCase)
            && use.PluginKey is not null
            && (Key is null || string.Equals(use.PluginKey, Key, StringComparison.Ordinal)),
        _ => false,
    };

    /// <summary>The entry as it's written in the vault.</summary>
    public override string ToString() => Kind switch
    {
        AllowKind.Anyone => "*",
        AllowKind.Signer => SignerPrefix + Key,
        AllowKind.Pipeline => PipelinePrefix + Name + (Key is null ? "" : "@" + Key),
        _ => PluginPrefix + Name + (Key is null ? "" : "@" + Key),
    };
}
