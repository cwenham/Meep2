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

    private static async Task<Vault> VaultWith(TemporaryFolder folder, params string[] allow)
    {
        var options = Options(folder);
        await using (var store = await SecretStore.CreateAsync(options))
            await store.SetAsync(new SecretName("deepseek"), Encoding.UTF8.GetBytes("sk-test"), new SecretMetadata { Allow = allow });
        return new Vault(new SecretStoreProvider(options));
    }

    private sealed record Vault(SecretStoreProvider Provider) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Provider.DisposeAsync();
    }

    // Runs words through the reader, from a source with these options, and returns the errors that reached the end.
    private static async Task<IReadOnlyList<ErrorMessage>> Run(
        ReadSecret reader,
        Func<string, string?, ISecretStore>? secrets,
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
    public async Task A_host_binds_the_vault_to_a_pipeline_and_the_allow_list_decides()
    {
        using var folder = new TemporaryFolder();
        await using var vault = await VaultWith(folder, "pipeline:newsletter");
        var newsletter = vault.Provider.For("newsletter");
        await Assert.That(vault.Provider.For("newsletter")).IsSameReferenceAs(newsletter);

        using (var lease = await newsletter.GetAsync(new SecretName("deepseek"), CancellationToken.None))
            await Assert.That(lease.Text).IsEqualTo("sk-test");

        // A module can't see the vault's own exceptions, so a refusal comes as the SDK's.
        var other = vault.Provider.For("other");
        var error = await Assert.ThrowsAsync<PermissionDeniedException>(async () =>
        {
            using var lease = await other.GetAsync(new SecretName("deepseek"), CancellationToken.None);
        });
        await Assert.That(error!.Message).Contains("isn't allowed");
        await Assert.That(error.Needed.ToString()).IsEqualTo(MeepPermissions.SecretsRead);

        var missing = await Assert.ThrowsAsync<SecretUnavailableException>(async () =>
        {
            using var lease = await newsletter.GetAsync(new SecretName("nothing"), CancellationToken.None);
        });
        await Assert.That(missing!.Secret).IsEqualTo("nothing");
        await Assert.That(missing.Message).Contains("meep secrets set nothing");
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
    public async Task A_module_is_bound_to_its_plugin_as_well_as_its_pipeline()
    {
        using var folder = new TemporaryFolder();
        await using var vault = await VaultWith(folder, "plugin:Meep2.Tests");
        var reader = new ReadSecret();

        var errors = await Run(reader, vault.Provider.For);

        await Assert.That(errors).IsEmpty();
        await Assert.That(reader.Read).IsEquivalentTo(new[] { "sk-test" });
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
