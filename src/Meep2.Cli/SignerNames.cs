using Meep2.Secrets;
using Meep2.Security;

namespace Meep2.Cli;

/// <summary>
/// The keys in <c>allowed_signers</c>, by name, for <c>meep secrets</c>: so an allow entry can be given as
/// <c>--by alice</c> rather than a fingerprint, and shown as <c>pipeline:newsletter@alice</c> (Q674). The vault itself
/// only ever holds fingerprints.
/// </summary>
internal sealed class SignerNames(string file, Func<TrustedKeys> load)
{
    private TrustedKeys? _keys;

    /// <summary>The names of the keys in <c>allowed_signers</c> in Meep's folder <paramref name="home"/>.</summary>
    public static SignerNames In(string home)
    {
        var file = Path.Combine(home, "allowed_signers");
        return new SignerNames(file, () => TrustedKeys.Load(file));
    }

    private TrustedKeys Keys
    {
        get
        {
            try
            {
                return _keys ??= load();
            }
            catch (TrustStoreException exception)
            {
                throw new FormatException(exception.Message, exception);
            }
        }
    }

    /// <summary>
    /// A key's fingerprint, given as one (<c>SHA256:…</c>) or as its name in <c>allowed_signers</c>. Throws
    /// <see cref="FormatException"/> if no key, or more than one, has that name.
    /// </summary>
    public string Fingerprint(string nameOrKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nameOrKey);
        nameOrKey = nameOrKey.Trim();
        if (AllowEntry.IsKey(nameOrKey))
            return nameOrKey;
        var named = Keys.Keys.Where(key => string.Equals(key.Name, nameOrKey, StringComparison.OrdinalIgnoreCase))
            .Select(key => key.Fingerprint)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return named switch
        {
            [var only] => only,
            [] => throw new FormatException($"There's no key called {nameOrKey} in {file}. Give the key's fingerprint, SHA256:…, which meep keys list shows, or a refusal names."),
            _ => throw new FormatException($"{nameOrKey} has {named.Count} keys in {file}. Give the one you mean by its fingerprint: {string.Join(", ", named)}."),
        };
    }

    /// <summary>
    /// An entry as it's typed, with a key's name after <c>@</c> or <c>signer:</c>, as the vault keeps it, with the
    /// fingerprint. Throws <see cref="FormatException"/> if it isn't an entry, or names a key that can't be found.
    /// </summary>
    public string Entry(string typed)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(typed);
        typed = typed.Trim();
        const string signer = "signer:";
        if (typed.StartsWith(signer, StringComparison.OrdinalIgnoreCase))
            typed = signer + Fingerprint(typed[signer.Length..]);
        else if ((typed.StartsWith("pipeline:", StringComparison.OrdinalIgnoreCase) || typed.StartsWith("plugin:", StringComparison.OrdinalIgnoreCase))
            && typed.LastIndexOf('@') is var at and > 0)
            typed = typed[..(at + 1)] + Fingerprint(typed[(at + 1)..]);
        return AllowEntry.Parse(typed).ToString();
    }

    /// <summary>An entry as the vault keeps it, shown with its key's name where <c>allowed_signers</c> has just one key by that fingerprint.</summary>
    public string Show(string entry)
    {
        if (!AllowEntry.TryParse(entry, out var parsed, out _) || parsed.Key is not { } fingerprint)
            return entry;
        string? name;
        try
        {
            var named = Keys.Keys.Where(key => key.Fingerprint == fingerprint).Select(key => key.Name).Distinct(StringComparer.Ordinal).ToList();
            name = named is [var only] ? only : null;
        }
        catch (FormatException)
        {
            name = null;
        }
        if (name is null)
            return entry;
        return parsed.Kind == AllowKind.Signer ? $"signer:{name}" : $"{entry[..entry.LastIndexOf('@')]}@{name}";
    }
}
