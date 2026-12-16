using Meep2.Secrets;
using Meep2.Tests.Support;

namespace Meep2.Tests;

/// <summary>Where a vault's passphrase comes from without a terminal (Q677): a systemd credential, a file, a variable.</summary>
public class VaultPassphraseTests
{
    private static Func<string, string?> Variables(params (string Name, string Value)[] set) =>
        name => set.FirstOrDefault(variable => variable.Name == name).Value;

    private static string NoDecrypt(string file) => throw new InvalidOperationException("nothing is sealed here");

    private static string Private(TemporaryFolder folder, string name, string text)
    {
        var path = Path.Combine(folder.Path, name);
        File.WriteAllText(path, text);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return path;
    }

    [Test]
    public async Task A_systemd_credential_comes_first_then_a_file_then_the_variable()
    {
        using var credentials = new TemporaryFolder();
        using var files = new TemporaryFolder();
        Private(credentials, VaultPassphrase.CredentialName, "from systemd\n");
        var file = Private(files, "passphrase", "from a file\n");

        await Assert.That(VaultPassphrase.From(Variables(
            ("CREDENTIALS_DIRECTORY", credentials.Path), (VaultPassphrase.FileVariable, file), (VaultPassphrase.Variable, "from the variable")), NoDecrypt)).IsEqualTo("from systemd");
        await Assert.That(VaultPassphrase.From(Variables(
            ("CREDENTIALS_DIRECTORY", files.Path), (VaultPassphrase.FileVariable, file), (VaultPassphrase.Variable, "from the variable")), NoDecrypt)).IsEqualTo("from a file");
        await Assert.That(VaultPassphrase.From(Variables((VaultPassphrase.Variable, "from the variable")), NoDecrypt)).IsEqualTo("from the variable");
        await Assert.That(VaultPassphrase.From(Variables(), NoDecrypt)).IsNull();

        // A user service names a file sealed with systemd-creds --user, which comes after the system's credential.
        await Assert.That(VaultPassphrase.From(
            Variables((VaultPassphrase.CredentialVariable, "/home/me/.meep/daemon/vault-passphrase.cred"), (VaultPassphrase.Variable, "from the variable")),
            sealedFile => $"opened {sealedFile}\n")).IsEqualTo("opened /home/me/.meep/daemon/vault-passphrase.cred");
    }

    [Test]
    public async Task A_passphrase_file_others_can_read_is_refused()
    {
        if (OperatingSystem.IsWindows())
            return;
        using var folder = new TemporaryFolder();
        var file = Private(folder, "passphrase", "secret");
        File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead);

        var error = await Assert.ThrowsAsync<SecretStoreException>(() => Task.FromResult(VaultPassphrase.From(Variables((VaultPassphrase.FileVariable, file)), NoDecrypt)));
        await Assert.That(error!.Message).Contains("others can read it");

        var missing = await Assert.ThrowsAsync<SecretStoreException>(() => Task.FromResult(VaultPassphrase.From(Variables((VaultPassphrase.FileVariable, file + ".missing")), NoDecrypt)));
        await Assert.That(missing!.Message).Contains("no such file");
    }
}
