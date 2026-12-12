namespace Meep2.Secrets;

/// <summary>How to find and open the vault, and who is asking for it.</summary>
public sealed record SecretStoreOptions
{
    /// <summary>Meep's own folder, <c>~/.meep</c> or <c>MEEP_HOME</c>. The vault is in its <c>secrets</c> folder.</summary>
    public required string Home { get; init; }

    /// <summary>
    /// Asks for the passphrase. The CLI reads it from the terminal with echo off; tests return one. Without it, a
    /// vault can't be opened or made.
    /// </summary>
    public Func<CancellationToken, ValueTask<string>>? Passphrase { get; init; }

    /// <summary>How many PBKDF2 rounds the passphrase wrapper uses. 600,000 unless a test lowers it.</summary>
    public int Iterations { get; init; } = 600_000;

    /// <summary>The clock, for the times in the vault's metadata.</summary>
    public TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>The folder the vault is in.</summary>
    public string Folder => Path.Combine(Home, "secrets");

    /// <summary>The vault itself.</summary>
    public string File => Path.Combine(Folder, "vault.json");

    /// <summary>The previous version of the vault, kept for a torn write.</summary>
    public string Backup => File + ".bak";

    /// <summary>The file a writer holds exclusively while it changes the vault.</summary>
    public string Lock => Path.Combine(Folder, "vault.lock");
}
