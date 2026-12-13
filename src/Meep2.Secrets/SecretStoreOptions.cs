namespace Meep2.Secrets;

/// <summary>How to find and open the vault, and who is asking for it.</summary>
public sealed record SecretStoreOptions
{
    /// <summary>Meep's own folder, <c>~/.meep</c> or <c>MEEP_HOME</c>. The vault is in its <c>secrets</c> folder.</summary>
    public required string Home { get; init; }

    /// <summary>How a new vault's master key is kept. <see cref="SecretWrapper.Auto"/> by default.</summary>
    public SecretWrapper Wrapper { get; init; } = SecretWrapper.Auto;

    /// <summary>
    /// Asks for the passphrase, for a vault that uses one. The CLI reads it from the terminal with echo off; tests
    /// return one. A passphrase vault can't be opened or made without it; a Keychain vault doesn't need it.
    /// </summary>
    public Func<CancellationToken, ValueTask<string>>? Passphrase { get; init; }

    /// <summary>How many PBKDF2 rounds the passphrase wrapper uses. 600,000 unless a test lowers it.</summary>
    public int Iterations { get; init; } = 600_000;

    /// <summary>The clock, for the times in the vault's metadata.</summary>
    public TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>
    /// The daemon's settings: a passphrase comes from <c>MEEP_VAULT_PASSPHRASE</c>, because a daemon has no terminal
    /// to ask on, and a Keychain vault needs none. A pipeline that never reads a secret never opens the vault.
    /// </summary>
    public static SecretStoreOptions ForDaemon(string home) => new()
    {
        Home = home,
        Passphrase = _ => ValueTask.FromResult(
            Environment.GetEnvironmentVariable("MEEP_VAULT_PASSPHRASE") is { Length: > 0 } passphrase
                ? passphrase
                : throw new SecretStoreException("This Meep can't ask for a vault passphrase. Set MEEP_VAULT_PASSPHRASE in the daemon's environment, or use a vault whose key is in the macOS Keychain.")),
    };

    /// <summary>The folder the vault is in.</summary>
    public string Folder => Path.Combine(Home, "secrets");

    /// <summary>The vault itself.</summary>
    public string File => Path.Combine(Folder, "vault.json");

    /// <summary>The previous version of the vault, kept for a torn write.</summary>
    public string Backup => File + ".bak";

    /// <summary>The file a writer holds exclusively while it changes the vault.</summary>
    public string Lock => Path.Combine(Folder, "vault.lock");
}
