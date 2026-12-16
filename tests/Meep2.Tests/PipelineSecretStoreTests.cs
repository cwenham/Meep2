using System.Collections.Concurrent;
using System.Text;
using Meep2.Runtime;
using Meep2.Secrets;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Secrets;
using Meep2.SDK.Security;
using Meep2.Tests.Support;

namespace Meep2.Tests;

/// <summary>
/// How a host binds the vault to a pipeline, and how a module reads a secret through <c>context.ReadSecretAsync</c>:
/// <c>meep.secrets.read</c> first, then the secret's allow-list.
/// </summary>
public class PipelineSecretStoreTests
{
    private const string Passphrase = "correct horse battery staple";

    private static SecretStoreOptions Options(TemporaryFolder folder) => new()
    {
        Home = folder.Path,
        Wrapper = SecretWrapper.Passphrase,
        Passphrase = _ => ValueTask.FromResult(Passphrase),
        Iterations = 1_000,
    };

    private static readonly PipelineCredential s_owner = PipelineCredential.Owner("the test's own");

    private sealed class ReadSecret(string name = "deepseek", bool writtenInFull = true) : AInflection<Word>
    {
        public ConcurrentQueue<string> Read { get; } = new();

        protected override async ValueTask HandleAsync(Word message, ModuleContext context, CancellationToken cancellationToken)
        {
            using var lease = await context.ReadSecretAsync(new SecretName(name), message, writtenInFull, cancellationToken);
            Read.Enqueue(lease.Text);
        }
    }

    private const string Alice = "SHA256:aliceAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private const string Mallory = "SHA256:malloryAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";

    private static Task<Vault> VaultWith(TemporaryFolder folder, params string[] allow) => VaultWith(folder, ask: null, allow);

    private static async Task<Vault> VaultWith(TemporaryFolder folder, Func<SecretQuestion, CancellationToken, ValueTask<SecretAnswer>>? ask, params string[] allow)
    {
        var options = Options(folder);
        await using (var store = await SecretStore.CreateAsync(options))
            await store.SetAsync(new SecretName("deepseek"), Encoding.UTF8.GetBytes("sk-test"), new SecretMetadata { Allow = allow });
        return new Vault(new SecretStoreProvider(options) { Ask = ask });
    }

    // Who is asking, as a host would say: by default the owner's pipeline "newsletter", from no plugin.
    private static SecretAsker Asker(string pipeline = "newsletter", PipelineCredential? credential = null, string? plugin = null, string? pluginKey = null) =>
        new(pipeline, credential ?? s_owner, new ModuleInfo(2, "ReadSecret", null)) { Plugin = plugin, PluginKey = pluginKey };

    private static async Task<string> Read(SecretStoreProvider provider, SecretAsker asker)
    {
        using var lease = await provider.For(asker).GetAsync(new SecretName("deepseek"), CancellationToken.None);
        return lease.Text;
    }

    private sealed record Vault(SecretStoreProvider Provider) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Provider.DisposeAsync();
    }

    // Runs words through the reader, from a source with these options, and returns the errors that reached the end.
    private static async Task<IReadOnlyList<ErrorMessage>> Run(
        ReadSecret reader,
        Func<SecretAsker, ISecretStore>? secrets,
        PipelineCredential? credential = null,
        NodeOptions? source = null,
        int words = 1)
    {
        var errors = new ConcurrentQueue<ErrorMessage>();
        var builder = new PipelineBuilder("newsletter", new PipelineOptions
        {
            SecretStore = secrets,
            Credential = credential ?? s_owner,
            UnhandledError = errors.Enqueue,
        });
        builder.Chain(
            builder.AddSource(() => new Messages([.. Enumerable.Range(1, words).Select(n => new Word($"go {n}"))]), options: source),
            builder.Add(() => reader));
        await using var pipeline = builder.Build();
        await Wait.For(pipeline.RunAsync());
        return [.. errors];
    }

    [Test]
    public async Task A_host_binds_the_vault_to_who_asks_and_the_allow_list_decides()
    {
        using var folder = new TemporaryFolder();
        await using var vault = await VaultWith(folder, "pipeline:newsletter");
        await Assert.That(await Read(vault.Provider, Asker())).IsEqualTo("sk-test");

        // A module can't see the vault's own exceptions, so a refusal comes as the SDK's.
        var error = await Assert.ThrowsAsync<PermissionDeniedException>(async () => await Read(vault.Provider, Asker("other")));
        await Assert.That(error!.Message).Contains("isn't allowed");
        await Assert.That(error.Message).Contains("meep secrets allow deepseek --pipeline other");
        await Assert.That(error.Needed.ToString()).IsEqualTo(MeepPermissions.SecretsRead);

        var missing = await Assert.ThrowsAsync<SecretUnavailableException>(async () =>
        {
            using var lease = await vault.Provider.For(Asker()).GetAsync(new SecretName("nothing"), CancellationToken.None);
        });
        await Assert.That(missing!.Secret).IsEqualTo("nothing");
        await Assert.That(missing.Message).Contains("meep secrets set nothing");
    }

    [Test]
    public async Task A_pipeline_entry_is_the_owners_pipeline_of_that_name_unless_it_names_a_key()
    {
        using var folder = new TemporaryFolder();
        await using var vault = await VaultWith(folder, "pipeline:newsletter", $"pipeline:digest@{Alice}");

        // The owner's own newsletter reads it; one signed by someone else, or started by a client, taking the name doesn't (Q674).
        await Assert.That(await Read(vault.Provider, Asker())).IsEqualTo("sk-test");
        var signed = await Assert.ThrowsAsync<PermissionDeniedException>(async () =>
            await Read(vault.Provider, Asker(credential: PipelineCredential.SignedBy("mallory", Mallory))));
        await Assert.That(signed!.Message).Contains($"--pipeline newsletter --by {Mallory}");
        await Assert.ThrowsAsync<PermissionDeniedException>(async () =>
            await Read(vault.Provider, Asker(credential: s_owner with { StartedBy = "mallory-laptop", StarterFingerprint = Mallory })));

        // An entry with a key is that key's pipeline of that name, signed or started by it.
        await Assert.That(await Read(vault.Provider, Asker("digest", PipelineCredential.SignedBy("alice", Alice)))).IsEqualTo("sk-test");
        await Assert.That(await Read(vault.Provider, Asker("digest", s_owner with { StartedBy = "alice-laptop", StarterFingerprint = Alice }))).IsEqualTo("sk-test");
        await Assert.ThrowsAsync<PermissionDeniedException>(async () => await Read(vault.Provider, Asker("digest")));
        await Assert.ThrowsAsync<PermissionDeniedException>(async () => await Read(vault.Provider, Asker("digest", PipelineCredential.SignedBy("mallory", Mallory))));
    }

    [Test]
    public async Task A_signer_entry_is_every_pipeline_that_key_vouches_for()
    {
        using var folder = new TemporaryFolder();
        await using var vault = await VaultWith(folder, $"signer:{Alice}");

        await Assert.That(await Read(vault.Provider, Asker("anything", PipelineCredential.SignedBy("alice", Alice)))).IsEqualTo("sk-test");
        // A signed pipeline is its signer's even when a client started it: the signer vouches for what it does.
        await Assert.That(await Read(vault.Provider, Asker("anything", PipelineCredential.SignedBy("alice", Alice) with { StartedBy = "bob", StarterFingerprint = Mallory }))).IsEqualTo("sk-test");
        await Assert.ThrowsAsync<PermissionDeniedException>(async () => await Read(vault.Provider, Asker("anything")));
        await Assert.ThrowsAsync<PermissionDeniedException>(async () => await Read(vault.Provider, Asker("anything", PipelineCredential.None("nobody vouches"))));
    }

    [Test]
    public async Task A_plugin_entry_needs_a_signature_from_a_key_you_trust()
    {
        using var folder = new TemporaryFolder();
        await using var vault = await VaultWith(folder, "plugin:Meep.Agents", $"plugin:Meep.Pinned@{Alice}");

        await Assert.That(await Read(vault.Provider, Asker("x", plugin: "Meep.Agents", pluginKey: Mallory))).IsEqualTo("sk-test");
        var unsigned = await Assert.ThrowsAsync<PermissionDeniedException>(async () => await Read(vault.Provider, Asker("x", PipelineCredential.None("nobody vouches"), plugin: "Meep.Agents")));
        await Assert.That(unsigned!.Message).Contains("no allow entry but * could name it");

        await Assert.That(await Read(vault.Provider, Asker("x", plugin: "Meep.Pinned", pluginKey: Alice))).IsEqualTo("sk-test");
        await Assert.ThrowsAsync<PermissionDeniedException>(async () => await Read(vault.Provider, Asker("x", plugin: "Meep.Pinned", pluginKey: Mallory)));
    }

    [Test]
    public async Task Allow_entries_are_read_and_written_back_the_same()
    {
        foreach (var text in new[] { "*", "pipeline:newsletter", $"pipeline:news@x@{Alice}", $"signer:{Alice}", "plugin:Meep.Agents", $"plugin:Meep.Agents@{Alice}" })
            await Assert.That(AllowEntry.Parse(text).ToString()).IsEqualTo(text);
        foreach (var text in new[] { "", "pipeline:", "pipeline:news@alice", "signer:alice", "plugin:@" + Alice, "anyone" })
            await Assert.That(AllowEntry.TryParse(text, out _, out _)).IsFalse();
        await Assert.That(AllowEntry.Parse("PIPELINE:News").Matches(new SecretUse("news"))).IsTrue();
    }

    [Test]
    public async Task Asked_this_run_reads_without_changing_the_vault_and_asks_once()
    {
        using var folder = new TemporaryFolder();
        var asked = new ConcurrentQueue<SecretQuestion>();
        await using var vault = await VaultWith(folder, (question, _) =>
        {
            asked.Enqueue(question);
            return ValueTask.FromResult(SecretAnswer.ThisRun);
        }, "pipeline:other");

        await Assert.That(await Read(vault.Provider, Asker())).IsEqualTo("sk-test");
        await Assert.That(await Read(vault.Provider, Asker())).IsEqualTo("sk-test");
        await Assert.That(asked.Count).IsEqualTo(1);
        await Assert.That(asked.Single().Entry).IsEqualTo("pipeline:newsletter");
        await Assert.That(asked.Single().ToString()).Contains("newsletter asks for the secret \"deepseek\", for ReadSecret #2");

        await using var store = await SecretStore.OpenAsync(Options(folder));
        await Assert.That((await store.ListAsync()).Single().Allowed).IsEquivalentTo(new[] { "pipeline:other" });
    }

    [Test]
    public async Task Asked_always_adds_the_entry_to_the_vault()
    {
        using var folder = new TemporaryFolder();
        await using var vault = await VaultWith(folder, (_, _) => ValueTask.FromResult(SecretAnswer.Always));

        await Assert.That(await Read(vault.Provider, Asker("digest", PipelineCredential.SignedBy("alice", Alice)))).IsEqualTo("sk-test");

        await using var store = await SecretStore.OpenAsync(Options(folder));
        await Assert.That((await store.ListAsync()).Single().Allowed).IsEquivalentTo(new[] { $"pipeline:digest@{Alice}" });
    }

    [Test]
    public async Task Asked_no_refuses_and_isnt_asked_again()
    {
        using var folder = new TemporaryFolder();
        var asked = 0;
        await using var vault = await VaultWith(folder, (_, _) =>
        {
            Interlocked.Increment(ref asked);
            return ValueTask.FromResult(SecretAnswer.No);
        });

        await Assert.ThrowsAsync<PermissionDeniedException>(async () => await Read(vault.Provider, Asker()));
        await Assert.ThrowsAsync<PermissionDeniedException>(async () => await Read(vault.Provider, Asker()));
        await Assert.That(asked).IsEqualTo(1);
    }

    [Test]
    public async Task Nobody_is_asked_about_a_pipeline_nobody_vouches_for()
    {
        using var folder = new TemporaryFolder();
        var asked = 0;
        await using var vault = await VaultWith(folder, (_, _) =>
        {
            Interlocked.Increment(ref asked);
            return ValueTask.FromResult(SecretAnswer.Always);
        });

        await Assert.ThrowsAsync<PermissionDeniedException>(async () => await Read(vault.Provider, Asker(credential: PipelineCredential.None("nobody vouches"))));
        await Assert.That(asked).IsEqualTo(0);
    }

    [Test]
    public async Task Opening_now_asks_again_for_a_wrong_passphrase_and_says_why_it_failed()
    {
        using var folder = new TemporaryFolder();
        await (await VaultWith(folder, "*")).DisposeAsync();
        var tries = 0;
        var options = Options(folder) with
        {
            Passphrase = _ => ValueTask.FromResult(Interlocked.Increment(ref tries) < 3 ? "wrong" : Passphrase),
        };
        await using (var provider = new SecretStoreProvider(options))
        {
            await provider.OpenNowAsync(attempts: 3);
            await Assert.That(tries).IsEqualTo(3);
            await Assert.That(await Read(provider, Asker())).IsEqualTo("sk-test");
        }

        tries = 0;
        await using var failing = new SecretStoreProvider(Options(folder) with
        {
            Passphrase = _ =>
            {
                Interlocked.Increment(ref tries);
                return ValueTask.FromResult("wrong");
            },
        });
        var failed = await Assert.ThrowsAsync<SecretStoreException>(async () => await failing.OpenNowAsync(attempts: 2));
        await Assert.That(failed!.Message).Contains("doesn't open the vault");
        await Assert.That(tries).IsEqualTo(2);

        // With no vault there's nothing to open, and nothing is asked.
        using var empty = new TemporaryFolder();
        await using var none = new SecretStoreProvider(Options(empty) with { Passphrase = _ => throw new InvalidOperationException("asked") });
        await none.OpenNowAsync();
    }

    [Test]
    public async Task A_module_reads_a_secret_through_its_context()
    {
        using var folder = new TemporaryFolder();
        await using var vault = await VaultWith(folder, "pipeline:newsletter");
        var reader = new ReadSecret();

        var errors = await Run(reader, vault.Provider.For);

        await Assert.That(errors).IsEmpty();
        await Assert.That(reader.Read).IsEquivalentTo(new[] { "sk-test" });
    }

    [Test]
    public async Task A_module_from_no_signed_plugin_matches_no_plugin_entry()
    {
        using var folder = new TemporaryFolder();
        await using var vault = await VaultWith(folder, "plugin:Meep2.Tests");
        var reader = new ReadSecret();

        var errors = await Run(reader, vault.Provider.For);

        await Assert.That(reader.Read).IsEmpty();
        await Assert.That(errors.Single()).IsTypeOf<PermissionDenied>();
    }

    [Test]
    public async Task A_secret_its_allow_list_refuses_is_a_refusal_not_a_fault()
    {
        using var folder = new TemporaryFolder();
        await using var vault = await VaultWith(folder, "pipeline:other");
        var reader = new ReadSecret();

        var errors = await Run(reader, vault.Provider.For, words: 3);

        await Assert.That(errors.Count).IsEqualTo(3);
        await Assert.That(errors.All(error => error is PermissionDenied)).IsTrue();
        await Assert.That(errors[0].Error).Contains("isn't allowed for the pipeline \"newsletter\"");
    }

    [Test]
    public async Task A_missing_secret_is_an_error_for_each_message_without_stopping_the_module()
    {
        using var folder = new TemporaryFolder();
        await using var vault = await VaultWith(folder, "*");
        var reader = new ReadSecret("nothing");

        var errors = await Run(reader, vault.Provider.For, words: 12);

        await Assert.That(errors.Count).IsEqualTo(12);
        await Assert.That(errors.All(error => error.Exception is SecretUnavailableException)).IsTrue();
        await Assert.That(errors[0].Error).Contains("There's no secret called \"nothing\"");
    }

    [Test]
    public async Task A_pipeline_with_no_vault_says_so()
    {
        var reader = new ReadSecret();

        var errors = await Run(reader, secrets: null);

        await Assert.That(errors.Single().Exception).IsTypeOf<SecretUnavailableException>();
        await Assert.That(errors.Single().Error).Contains("This pipeline has no vault");
    }

    [Test]
    public async Task A_pipeline_that_holds_nothing_reads_no_secret()
    {
        using var folder = new TemporaryFolder();
        await using var vault = await VaultWith(folder, "*");
        var reader = new ReadSecret();

        var errors = await Run(reader, vault.Provider.For, credential: PipelineCredential.None("no one vouches for it"));

        await Assert.That(reader.Read).IsEmpty();
        var denied = (PermissionDenied)errors.Single();
        await Assert.That(denied.Needed.Single().ToString()).IsEqualTo(MeepPermissions.SecretsRead);
    }

    [Test]
    public async Task Text_from_outside_can_use_a_secret_the_pipeline_named_but_not_choose_one()
    {
        using var folder = new TemporaryFolder();
        await using var vault = await VaultWith(folder, "*");
        var untrusted = new NodeOptions { Trust = [] };

        var named = new ReadSecret(writtenInFull: true);
        await Assert.That(await Run(named, vault.Provider.For, source: untrusted)).IsEmpty();
        await Assert.That(named.Read).IsEquivalentTo(new[] { "sk-test" });

        var chosen = new ReadSecret(writtenInFull: false);
        var errors = await Run(chosen, vault.Provider.For, source: untrusted);
        await Assert.That(chosen.Read).IsEmpty();
        await Assert.That(errors.Single()).IsTypeOf<PermissionDenied>();
        await Assert.That(errors.Single().Error).Contains("meep.secrets.read");
    }

    [Test]
    public async Task A_scoped_permission_reaches_only_the_secrets_it_names()
    {
        using var folder = new TemporaryFolder();
        await using var vault = await VaultWith(folder, "*");
        var scoped = new NodeOptions { Trust = [PermissionName.Parse("meep.secrets.read:other")] };

        var reader = new ReadSecret(writtenInFull: false);
        var errors = await Run(reader, vault.Provider.For, source: scoped);

        await Assert.That(reader.Read).IsEmpty();
        await Assert.That(errors.Single()).IsTypeOf<PermissionDenied>();
    }
}
