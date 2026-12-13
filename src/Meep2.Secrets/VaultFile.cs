namespace Meep2.Secrets;

/// <summary>What <c>vault.json</c> holds: metadata, the wrapped master key and the encrypted values.</summary>
internal sealed record VaultFile
{
    /// <summary>The format's version. Only 1 is read.</summary>
    public int Version { get; init; } = 1;

    /// <summary>A random ID, so a secret can't be moved from one vault to another.</summary>
    public string Id { get; init; } = "";

    /// <summary>When the vault was made.</summary>
    public DateTimeOffset Created { get; init; }

    /// <summary>The ways the master key can be unwrapped, one per platform or passphrase.</summary>
    public List<VaultWrapper> Wrappers { get; init; } = [];

    /// <summary>The secrets, encrypted under keys derived from the master key.</summary>
    public List<VaultSecret> Secrets { get; init; } = [];

    /// <summary>A MAC over the secret metadata, so a writer can't widen an allow-list unnoticed.</summary>
    public string? MetadataMac { get; init; }
}

/// <summary>A wrapped master key. The wrapper's own key never touches the vault file.</summary>
internal sealed record VaultWrapper
{
    /// <summary>What kind of wrapper: <c>passphrase</c> for now, and <c>keychain</c>, <c>dpapi</c> or <c>secret-service</c> later.</summary>
    public string Kind { get; init; } = "";

    /// <summary>The key derivation, such as <c>pbkdf2-sha256</c>.</summary>
    public string Kdf { get; init; } = "";

    /// <summary>How many rounds the derivation used.</summary>
    public int Iterations { get; init; }

    /// <summary>The salt, in base64.</summary>
    public string Salt { get; init; } = "";

    /// <summary>The nonce, in base64.</summary>
    public string Nonce { get; init; } = "";

    /// <summary>The master key, encrypted, with its tag at the end, in base64.</summary>
    public string Wrapped { get; init; } = "";
}

/// <summary>One secret: metadata anyone may read, and a value only the master key opens.</summary>
internal sealed record VaultSecret
{
    /// <summary>The name, in lower case.</summary>
    public string Name { get; init; } = "";

    /// <summary>What it's for, or null.</summary>
    public string? Provider { get; init; }

    /// <summary>When it was first stored.</summary>
    public DateTimeOffset Created { get; init; }

    /// <summary>When its value or allow-list last changed.</summary>
    public DateTimeOffset Updated { get; init; }

    /// <summary>Who may use it: <c>*</c>, <c>pipeline:name</c> or <c>plugin:name</c>.</summary>
    public List<string> Allow { get; init; } = [];

    /// <summary>The nonce, in base64.</summary>
    public string Nonce { get; init; } = "";

    /// <summary>The value, encrypted, in base64.</summary>
    public string Ciphertext { get; init; } = "";

    /// <summary>The authentication tag, in base64.</summary>
    public string Tag { get; init; } = "";
}
