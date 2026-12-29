using System.Security.Cryptography;
using System.Text;
using Meep2.Secrets;
using Meep2.SDK.Secrets;
using Meep2.Tests.Support;

namespace Meep2.Tests;

/// <summary>The macOS Keychain wrapper: a key-encryption key in the Keychain and the master key in the vault file.</summary>
[NotInParallel(MacKeychain.InUse)]
public class KeychainVaultTests
{
    [Test]
    public async Task A_keychain_vault_opens_without_a_passphrase()
    {
        if (!OperatingSystem.IsMacOS())
            return;

        using var folder = new TemporaryFolder();
        var options = new SecretStoreOptions { Home = folder.Path, Wrapper = SecretWrapper.Keychain };
        string? id = null;
        try
        {
            await using (var store = await SecretStore.CreateAsync(options))
            {
                id = store.Id;
                await Assert.That(store.WrapperKind).IsEqualTo(KeychainWrapper.Kind);
                await store.SetAsync(new SecretName("deepseek"), Encoding.UTF8.GetBytes("sk-test"), new SecretMetadata { Allow = ["*"] });
                using (var lease = await store.GetAsync(new SecretName("deepseek"), new SecretUse()))
                    await Assert.That(lease.Text).IsEqualTo("sk-test");

                await store.RotateAsync();

                using (var rotated = await store.GetAsync(new SecretName("deepseek"), new SecretUse()))
                    await Assert.That(rotated.Text).IsEqualTo("sk-test");
            }

            await using (var reopened = await SecretStore.OpenAsync(options))
            {
                await Assert.That(reopened.WrapperKind).IsEqualTo(KeychainWrapper.Kind);
                using var lease = await reopened.GetAsync(new SecretName("deepseek"), new SecretUse());
                await Assert.That(lease.Text).IsEqualTo("sk-test");
            }
        }
        finally
        {
            if (id is not null)
                KeychainWrapper.DeleteKey(id);
        }
    }

    [Test]
    public async Task A_key_round_trips_through_the_keychain()
    {
        if (!OperatingSystem.IsMacOS())
            return;

        var id = Guid.NewGuid().ToString("N");
        var key = RandomNumberGenerator.GetBytes(32);
        try
        {
            var wrapper = KeychainWrapper.Wrap(key, id);
            var back = KeychainWrapper.Unwrap(wrapper, id);
            await Assert.That(back).IsEquivalentTo(key);
        }
        finally
        {
            KeychainWrapper.DeleteKey(id);
        }
    }

    [Test]
    public async Task A_missing_keychain_item_is_reported()
    {
        if (!OperatingSystem.IsMacOS())
            return;

        var id = Guid.NewGuid().ToString("N");
        var wrapper = new VaultWrapper
        {
            Kind = KeychainWrapper.Kind,
            Kdf = "none",
            Nonce = Convert.ToBase64String(new byte[12]),
            Wrapped = Convert.ToBase64String(new byte[48]),
        };

        var error = await Assert.ThrowsAsync<SecretStoreException>(() =>
        {
            KeychainWrapper.Unwrap(wrapper, id);
            return Task.CompletedTask;
        });

        await Assert.That(error!.Message).Contains("missing");
    }
}
