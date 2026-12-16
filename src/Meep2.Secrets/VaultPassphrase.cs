using System.Diagnostics;
using Meep2.Shared;

namespace Meep2.Secrets;

/// <summary>
/// Where a vault's passphrase comes from when nobody is at a terminal to type it (Q677), looked for in this order:
/// <list type="number">
/// <item><c>$CREDENTIALS_DIRECTORY/meep-vault-passphrase</c>, a systemd credential a system service loads with
/// <c>LoadCredentialEncrypted=</c>: kept encrypted at rest by the TPM or the host's key, and decrypted, while the
/// service runs, where only its user can read it.</item>
/// <item>The file <c>MEEP_VAULT_PASSPHRASE_CREDENTIAL</c> names, sealed with <c>systemd-creds --user encrypt</c>, which
/// Meep decrypts with <c>systemd-creds --user decrypt</c>: a user service's way, since a user's service manager can't
/// load encrypted credentials itself (systemd 257 can't, at least).</item>
/// <item>The file <c>MEEP_VAULT_PASSPHRASE_FILE</c> names, which must be the user's alone, to read and to change.</item>
/// <item><c>MEEP_VAULT_PASSPHRASE</c>, which other programs can see more easily than either.</item>
/// </list>
/// </summary>
public static class VaultPassphrase
{
    /// <summary>The systemd credential's name: <c>LoadCredentialEncrypted=meep-vault-passphrase:…</c>.</summary>
    public const string CredentialName = "meep-vault-passphrase";

    /// <summary>The variable that names a file sealed with <c>systemd-creds --user encrypt</c>, for a user service.</summary>
    public const string CredentialVariable = "MEEP_VAULT_PASSPHRASE_CREDENTIAL";

    /// <summary>The variable that names a file holding the passphrase.</summary>
    public const string FileVariable = "MEEP_VAULT_PASSPHRASE_FILE";

    /// <summary>The variable that holds the passphrase itself.</summary>
    public const string Variable = "MEEP_VAULT_PASSPHRASE";

    /// <summary>Where each place is, for a message saying where to put the passphrase.</summary>
    public const string Places = $"a systemd credential called {CredentialName} (LoadCredentialEncrypted= for a system service, or a file sealed with systemd-creds --user and named by {CredentialVariable} for a user service), a file named by {FileVariable} that only this user can read, or {Variable}";

    /// <summary>
    /// The passphrase from the first of the places that gives one, or null if none does. Throws
    /// <see cref="SecretStoreException"/> if a file is named but others could read or change it, or it can't be read.
    /// </summary>
    public static string? FromEnvironment() => From(Environment.GetEnvironmentVariable, Decrypt);

    /// <summary>
    /// As <see cref="FromEnvironment"/>, with the variables <paramref name="variable"/> gives and a sealed file decrypted
    /// by <paramref name="decrypt"/>, for tests.
    /// </summary>
    public static string? From(Func<string, string?> variable, Func<string, string> decrypt)
    {
        ArgumentNullException.ThrowIfNull(variable);
        ArgumentNullException.ThrowIfNull(decrypt);
        if (variable("CREDENTIALS_DIRECTORY") is { Length: > 0 } credentials && Path.Combine(credentials, CredentialName) is var credential && File.Exists(credential))
            return Read(credential, "The systemd credential " + CredentialName);
        if (variable(CredentialVariable) is { Length: > 0 } sealedFile)
        {
            var text = decrypt(sealedFile).TrimEnd('\r', '\n');
            return text.Length > 0 ? text : throw new SecretStoreException($"{sealedFile}, which {CredentialVariable} names, holds an empty passphrase.");
        }
        if (variable(FileVariable) is { Length: > 0 } file)
        {
            if (WhyNotPrivate(file) is { } why)
                throw new SecretStoreException($"{FileVariable} names {file}, but {why}. Make it yours alone with chmod 600, in a folder only you can change.");
            return Read(file, file);
        }
        return variable(Variable) is { Length: > 0 } passphrase ? passphrase : null;
    }

    // Why a passphrase file isn't the user's alone: as a pipeline file must be to earn the owner's credential, and
    // unreadable by others too.
    private static string? WhyNotPrivate(string path)
    {
        if (!File.Exists(path))
            return "there's no such file";
        if (PrivateFolders.WhyNotUsersAlone(path) is { } why)
            return why;
        if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(path) & (UnixFileMode.GroupRead | UnixFileMode.OtherRead)) != 0)
            return "others can read it";
        return null;
    }

    // A file sealed with systemd-creds --user encrypt, opened by the same, which only this user on this machine can do.
    private static string Decrypt(string sealedFile)
    {
        if (!File.Exists(sealedFile))
            throw new SecretStoreException($"{CredentialVariable} names {sealedFile}, but there's no such file.");
        var start = new ProcessStartInfo("systemd-creds", ["--user", "decrypt", $"--name={CredentialName}", sealedFile, "-"])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        try
        {
            using var process = Process.Start(start) ?? throw new SecretStoreException("systemd-creds didn't start.");
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(TimeSpan.FromSeconds(30)))
            {
                process.Kill(entireProcessTree: true);
                throw new SecretStoreException($"systemd-creds took more than 30 seconds to decrypt {sealedFile}.");
            }
            return process.ExitCode == 0
                ? output.GetAwaiter().GetResult()
                : throw new SecretStoreException($"systemd-creds couldn't decrypt {sealedFile}, which {CredentialVariable} names: {error.GetAwaiter().GetResult().Trim()}");
        }
        catch (System.ComponentModel.Win32Exception exception)
        {
            throw new SecretStoreException($"{CredentialVariable} names a sealed file, but systemd-creds isn't on this machine.", exception);
        }
    }

    private static string Read(string path, string what)
    {
        try
        {
            var text = File.ReadAllText(path).TrimEnd('\r', '\n');
            return text.Length > 0 ? text : throw new SecretStoreException($"{what} is empty.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new SecretStoreException($"{what} can't be read: {exception.Message}", exception);
        }
    }
}
