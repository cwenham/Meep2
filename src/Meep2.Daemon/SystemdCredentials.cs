using Meep2.Shared;

namespace Meep2.Daemon;

/// <summary>
/// Secrets for a systemd service, sealed with <c>systemd-creds encrypt</c> and loaded with
/// <c>LoadCredentialEncrypted=</c>: systemd decrypts them as the service starts, with the TPM or the host's key (or,
/// for a user service, a key of the user's own), into memory only the service's user can read, at
/// <c>$CREDENTIALS_DIRECTORY/name</c>. The daemon's vault passphrase is kept this way (Q677).
/// </summary>
public static class SystemdCredentials
{
    /// <summary>
    /// Seals <paramref name="secret"/> as the credential <paramref name="name"/> into <paramref name="file"/>, which only
    /// its owner can read. <paramref name="user"/> seals it for a user service (systemd 256 or later), otherwise for a
    /// system service, which needs root.
    /// </summary>
    /// <exception cref="InvalidOperationException">systemd-creds isn't there, or refused, saying why.</exception>
    public static async Task EncryptAsync(string name, string secret, string file, bool user, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrEmpty(secret);
        ArgumentException.ThrowIfNullOrWhiteSpace(file);
        string[] arguments = [.. user ? ["--user"] : Array.Empty<string>(), "encrypt", $"--name={name}", "-", file];
        ProgramResult result;
        try
        {
            result = await ProgramRunner.RunAsync("systemd-creds", arguments, input: secret, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            throw new InvalidOperationException("systemd-creds isn't on this machine; it comes with systemd 250 or later.");
        }
        if (!result.Succeeded)
        {
            throw new InvalidOperationException(user
                ? $"systemd-creds --user encrypt failed ({result.Said}). A user service's credentials need systemd 256 or later."
                : $"systemd-creds encrypt failed: {result.Said}");
        }
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    /// <summary>The unit file's line that loads the credential: <c>LoadCredentialEncrypted=name:file</c>.</summary>
    public static string UnitLine(string name, string file) => $"LoadCredentialEncrypted={name}:{file}";
}
