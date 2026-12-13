using System.Text;
using System.Text.Json.Nodes;
using Meep2.Secrets;
using Meep2.SDK.Secrets;
using Meep2.Tests.Support;

namespace Meep2.Tests;

/// <summary>The vault in ~/.meep/secrets: encryption, the allow-list, the metadata MAC and rotation.</summary>
public class SecretStoreTests
{
    private const string Passphrase = "correct horse battery staple";

    private static SecretStoreOptions Options(TemporaryFolder folder, string? passphrase = null) => new()
    {
        Home = folder.Path,
        Wrapper = SecretWrapper.Passphrase,
        Passphrase = _ => ValueTask.FromResult(passphrase ?? Passphrase),
        Iterations = 1_000,
    };

    private static readonly byte[] s_value = Encoding.UTF8.GetBytes("sk-test");

    [Test]
    public async Task A_secret_round_trips_and_its_name_is_case_insensitive()
    {
        using var folder = new TemporaryFolder();
        var options = Options(folder);
        await using var store = await SecretStore.CreateAsync(options);

        await store.SetAsync(new SecretName("DeepSeek"), s_value, new SecretMetadata
        {
            Provider = "deepseek",
            Allow = ["pipeline:newsletter"],
        });

        using var lease = await store.GetAsync(new SecretName("deepseek"), new SecretUse("newsletter", "Meep.Agents"));
        await Assert.That(lease.Text).IsEqualTo("sk-test");

        var info = (await store.ListAsync()).Single();
        await Assert.That(info.Name).IsEqualTo("deepseek");
        await Assert.That(info.Provider).IsEqualTo("deepseek");
        await Assert.That(info.Allowed).IsEquivalentTo(new[] { "pipeline:newsletter" });
    }

    [Test]
    public async Task The_wrong_passphrase_does_not_open_the_vault()
    {
        using var folder = new TemporaryFolder();
        var options = Options(folder);
        await using var store = await SecretStore.CreateAsync(options);

        var wrong = options with { Passphrase = _ => ValueTask.FromResult("wrong") };
        var error = await Assert.ThrowsAsync<SecretStoreException>(async () =>
        {
            await SecretStore.OpenAsync(wrong);
        });

        await Assert.That(error!.Message).Contains("passphrase");
    }

    [Test]
    public async Task A_pipeline_not_on_the_allow_list_is_denied()
    {
        using var folder = new TemporaryFolder();
        var options = Options(folder);
        await using var store = await SecretStore.CreateAsync(options);
        await store.SetAsync(new SecretName("deepseek"), s_value, new SecretMetadata { Allow = ["pipeline:newsletter"] });

        var error = await Assert.ThrowsAsync<SecretAccessDeniedException>(async () =>
        {
            using var lease = await store.GetAsync(new SecretName("deepseek"), new SecretUse("other", "Meep.Agents"));
        });

        await Assert.That(error!.Message).Contains("meep secrets allow");
    }

    [Test]
    public async Task A_tampered_value_is_refused()
    {
        using var folder = new TemporaryFolder();
        var options = Options(folder);
        await using (var store = await SecretStore.CreateAsync(options))
            await store.SetAsync(new SecretName("deepseek"), s_value, new SecretMetadata { Allow = ["*"] });

        var json = JsonNode.Parse(await File.ReadAllTextAsync(options.File))!;
        var secret = json["secrets"]!.AsArray()[0]!;
        var bytes = Convert.FromBase64String(secret["ciphertext"]!.GetValue<string>());
        bytes[0] ^= 0xFF;
        secret["ciphertext"] = Convert.ToBase64String(bytes);
        await File.WriteAllTextAsync(options.File, json.ToJsonString());

        await using var reopened = await SecretStore.OpenAsync(options);
        var error = await Assert.ThrowsAsync<SecretStoreException>(async () =>
        {
            using var lease = await reopened.GetAsync(new SecretName("deepseek"), new SecretUse("newsletter", "Meep.Agents"));
        });

        await Assert.That(error!.Message).Contains("couldn't be decrypted");
    }

    [Test]
    public async Task A_tampered_allow_list_is_refused()
    {
        using var folder = new TemporaryFolder();
        var options = Options(folder);
        await using (var store = await SecretStore.CreateAsync(options))
            await store.SetAsync(new SecretName("deepseek"), s_value, new SecretMetadata { Allow = ["pipeline:newsletter"] });

        var json = JsonNode.Parse(await File.ReadAllTextAsync(options.File))!;
        var secret = json["secrets"]!.AsArray()[0]!;
        secret["allow"] = new JsonArray { JsonValue.Create("*") };
        await File.WriteAllTextAsync(options.File, json.ToJsonString());

        var error = await Assert.ThrowsAsync<SecretStoreException>(async () =>
        {
            await SecretStore.OpenAsync(options);
        });

        await Assert.That(error!.Message).Contains("metadata");
    }

    [Test]
    public async Task Allowing_a_pipeline_later_does_not_change_the_value()
    {
        using var folder = new TemporaryFolder();
        var options = Options(folder);
        await using var store = await SecretStore.CreateAsync(options);
        await store.SetAsync(new SecretName("deepseek"), s_value, new SecretMetadata { Allow = [] });

        await store.UpdateMetadataAsync(new SecretName("deepseek"), new SecretMetadata
        {
            Provider = "deepseek",
            Allow = ["pipeline:newsletter"],
        });

        using var lease = await store.GetAsync(new SecretName("deepseek"), new SecretUse("newsletter"));
        await Assert.That(lease.Text).IsEqualTo("sk-test");
        var info = (await store.ListAsync()).Single();
        await Assert.That(info.Provider).IsEqualTo("deepseek");
        await Assert.That(info.Allowed).IsEquivalentTo(new[] { "pipeline:newsletter" });
    }

    [Test]
    public async Task A_locked_vault_refuses_to_read()
    {
        using var folder = new TemporaryFolder();
        var options = Options(folder);
        await using var store = await SecretStore.CreateAsync(options);
        await store.SetAsync(new SecretName("deepseek"), s_value, new SecretMetadata { Allow = ["*"] });

        await store.LockAsync();

        await Assert.ThrowsAsync<SecretLockedException>(async () =>
        {
            using var lease = await store.GetAsync(new SecretName("deepseek"), new SecretUse());
        });
        await Assert.ThrowsAsync<SecretLockedException>(async () => await store.ListAsync());
    }

    [Test]
    public async Task Rotation_keeps_every_value_and_the_same_passphrase_opens_it()
    {
        using var folder = new TemporaryFolder();
        var options = Options(folder);
        await using var store = await SecretStore.CreateAsync(options);
        await store.SetAsync(new SecretName("one"), Encoding.UTF8.GetBytes("first"), new SecretMetadata { Allow = ["*"] });
        await store.SetAsync(new SecretName("two"), Encoding.UTF8.GetBytes("second"), new SecretMetadata { Allow = ["*"] });

        await store.RotateAsync();

        using (var one = await store.GetAsync(new SecretName("one"), new SecretUse()))
            await Assert.That(one.Text).IsEqualTo("first");
        using (var two = await store.GetAsync(new SecretName("two"), new SecretUse()))
            await Assert.That(two.Text).IsEqualTo("second");

        await store.DisposeAsync();
        await using var reopened = await SecretStore.OpenAsync(options);
        using var again = await reopened.GetAsync(new SecretName("one"), new SecretUse());
        await Assert.That(again.Text).IsEqualTo("first");
    }

    [Test]
    public async Task The_vault_and_its_folder_are_private_to_the_user()
    {
        using var folder = new TemporaryFolder();
        var options = Options(folder);
        await using var store = await SecretStore.CreateAsync(options);

        if (OperatingSystem.IsWindows())
            return;

        await Assert.That(File.GetUnixFileMode(options.File)).IsEqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        await Assert.That(File.GetUnixFileMode(options.Folder)).IsEqualTo(
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    [Test]
    public async Task A_second_create_is_refused()
    {
        using var folder = new TemporaryFolder();
        var options = Options(folder);
        await using var store = await SecretStore.CreateAsync(options);

        var error = await Assert.ThrowsAsync<SecretStoreException>(async () =>
        {
            await SecretStore.CreateAsync(options);
        });

        await Assert.That(error!.Message).Contains("already a vault");
    }

    [Test]
    public async Task A_second_write_keeps_the_previous_version()
    {
        using var folder = new TemporaryFolder();
        var options = Options(folder);
        await using var store = await SecretStore.CreateAsync(options);
        await store.SetAsync(new SecretName("one"), s_value, new SecretMetadata { Allow = ["*"] });
        await store.SetAsync(new SecretName("two"), s_value, new SecretMetadata { Allow = ["*"] });

        await Assert.That(File.Exists(options.Backup)).IsTrue();
    }

    [Test]
    public async Task A_name_is_a_word_and_is_kept_in_lower_case()
    {
        await Assert.That(new SecretName("DeepSeek-2").Value).IsEqualTo("deepseek-2");
        await Assert.That(() => new SecretName("not a name")).Throws<FormatException>();
        await Assert.That(() => new SecretName("_leading")).Throws<FormatException>();
    }

    [Test]
    public async Task A_change_another_process_makes_reaches_a_store_already_open()
    {
        using var folder = new TemporaryFolder();
        var options = Options(folder);
        await using var daemon = await SecretStore.CreateAsync(options);
        await daemon.SetAsync(new SecretName("deepseek"), s_value, new SecretMetadata { Allow = ["pipeline:newsletter"] });

        // meep secrets allow, run while the daemon holds the vault open.
        await using (var cli = await SecretStore.OpenAsync(options))
            await cli.UpdateMetadataAsync(new SecretName("deepseek"), new SecretMetadata { Allow = ["pipeline:newsletter", "pipeline:digest"] });

        using var lease = await daemon.GetAsync(new SecretName("deepseek"), new SecretUse("digest"));
        await Assert.That(lease.Text).IsEqualTo("sk-test");
        await Assert.That((await daemon.ListAsync()).Single().Allowed).IsEquivalentTo(new[] { "pipeline:newsletter", "pipeline:digest" });
    }

    [Test]
    public async Task Two_stores_writing_keep_both_changes()
    {
        using var folder = new TemporaryFolder();
        var options = Options(folder);
        await using var first = await SecretStore.CreateAsync(options);
        await using var second = await SecretStore.OpenAsync(options);

        await first.SetAsync(new SecretName("one"), Encoding.UTF8.GetBytes("first"), new SecretMetadata { Allow = ["*"] });
        await second.SetAsync(new SecretName("two"), Encoding.UTF8.GetBytes("second"), new SecretMetadata { Allow = ["*"] });

        await using var reopened = await SecretStore.OpenAsync(options);
        await Assert.That((await reopened.ListAsync()).Select(info => info.Name)).IsEquivalentTo(new[] { "one", "two" });
        using var one = await second.GetAsync(new SecretName("one"), new SecretUse());
        await Assert.That(one.Text).IsEqualTo("first");
    }

    [Test]
    public async Task A_rotation_another_process_makes_is_followed()
    {
        using var folder = new TemporaryFolder();
        var options = Options(folder);
        await using var daemon = await SecretStore.CreateAsync(options);
        await daemon.SetAsync(new SecretName("deepseek"), s_value, new SecretMetadata { Allow = ["*"] });

        await using (var cli = await SecretStore.OpenAsync(options))
            await cli.RotateAsync();

        using var lease = await daemon.GetAsync(new SecretName("deepseek"), new SecretUse());
        await Assert.That(lease.Text).IsEqualTo("sk-test");
        await daemon.SetAsync(new SecretName("later"), s_value, new SecretMetadata { Allow = ["*"] });
        await using var reopened = await SecretStore.OpenAsync(options);
        using var later = await reopened.GetAsync(new SecretName("later"), new SecretUse());
        await Assert.That(later.Text).IsEqualTo("sk-test");
    }

    [Test]
    public async Task A_store_already_open_refuses_a_vault_changed_outside_meep()
    {
        using var folder = new TemporaryFolder();
        var options = Options(folder);
        await using var store = await SecretStore.CreateAsync(options);
        await store.SetAsync(new SecretName("deepseek"), s_value, new SecretMetadata { Allow = ["pipeline:newsletter"] });

        var vault = JsonNode.Parse(await File.ReadAllTextAsync(options.File))!;
        vault["secrets"]![0]!["allow"] = new JsonArray { JsonValue.Create("*") };
        await File.WriteAllTextAsync(options.File, vault.ToJsonString());

        var error = await Assert.ThrowsAsync<SecretStoreException>(async () =>
        {
            using var lease = await store.GetAsync(new SecretName("deepseek"), new SecretUse("other"));
        });
        await Assert.That(error!.Message).Contains("changed outside Meep");
    }
}
