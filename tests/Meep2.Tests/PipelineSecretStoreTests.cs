using System.Text;
using Meep2.Runtime;
using Meep2.Secrets;
using Meep2.SDK.Modules;
using Meep2.SDK.Secrets;
using Meep2.Tests.Support;

namespace Meep2.Tests;

/// <summary>How a host binds the vault to a pipeline, and how a module reaches it through <c>context.Secrets</c>.</summary>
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

    private sealed class ReadSecret : AInflection<Word>
    {
        public string? Text { get; private set; }

        protected override async ValueTask HandleAsync(Word message, ModuleContext context, CancellationToken cancellationToken)
        {
            using var lease = await context.Secrets.GetAsync("deepseek", cancellationToken);
            Text = lease.Text;
        }
    }

    [Test]
    public async Task A_host_binds_the_vault_to_a_pipeline_and_the_allow_list_decides()
    {
        using var folder = new TemporaryFolder();
        var options = Options(folder);
        await using (var store = await SecretStore.CreateAsync(options))
            await store.SetAsync(new SecretName("deepseek"), Encoding.UTF8.GetBytes("sk-test"), new SecretMetadata { Allow = ["pipeline:newsletter"] });

        await using var provider = new SecretStoreProvider(options);
        var newsletter = provider.For("newsletter");
        await Assert.That(provider.For("newsletter")).IsSameReferenceAs(newsletter);

        using (var lease = await newsletter.GetAsync("deepseek", CancellationToken.None))
            await Assert.That(lease.Text).IsEqualTo("sk-test");

        var other = provider.For("other");
        var error = await Assert.ThrowsAsync<SecretAccessDeniedException>(async () =>
        {
            using var lease = await other.GetAsync("deepseek", CancellationToken.None);
        });
        await Assert.That(error!.Message).Contains("isn't allowed");
    }

    [Test]
    public async Task A_module_reads_a_secret_through_its_context()
    {
        using var folder = new TemporaryFolder();
        var options = Options(folder);
        await using (var store = await SecretStore.CreateAsync(options))
            await store.SetAsync(new SecretName("deepseek"), Encoding.UTF8.GetBytes("sk-test"), new SecretMetadata { Allow = ["pipeline:newsletter"] });

        await using var provider = new SecretStoreProvider(options);
        var reader = new ReadSecret();
        var builder = new PipelineBuilder("newsletter", new PipelineOptions { SecretStore = provider.For });
        builder.Chain(
            builder.AddSource(() => new Messages(new Word("go"))),
            builder.Add(() => reader));

        await using var pipeline = builder.Build();
        await Wait.For(pipeline.RunAsync());

        await Assert.That(reader.Text).IsEqualTo("sk-test");
    }

    [Test]
    public async Task A_module_is_bound_to_its_plugin_as_well_as_its_pipeline()
    {
        using var folder = new TemporaryFolder();
        var options = Options(folder);
        await using (var store = await SecretStore.CreateAsync(options))
            await store.SetAsync(new SecretName("deepseek"), Encoding.UTF8.GetBytes("sk-test"), new SecretMetadata { Allow = ["plugin:Meep2.Tests"] });

        await using var provider = new SecretStoreProvider(options);
        var reader = new ReadSecret();
        var builder = new PipelineBuilder("newsletter", new PipelineOptions { SecretStore = provider.For });
        builder.Chain(
            builder.AddSource(() => new Messages(new Word("go"))),
            builder.Add(() => reader));

        await using var pipeline = builder.Build();
        await Wait.For(pipeline.RunAsync());

        await Assert.That(reader.Text).IsEqualTo("sk-test");
    }
}
