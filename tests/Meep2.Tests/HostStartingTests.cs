using System.Collections.Concurrent;
using Meep2.Daemon;
using Meep2.Meeplang.Hosting;
using Meep2.Meeplang.Loading;
using Meep2.Modules;
using Meep2.Runtime;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;
using Meep2.Secrets;
using Meep2.Tests.Support;

namespace Meep2.Tests;

/// <summary>
/// Host's step before a pipeline starts, and the vault opened in it when a pipeline's verbs say they read secrets: a
/// pipeline whose vault can't be opened isn't started, nor restarted (Q676).
/// </summary>
public class HostStartingTests
{
    [Verb("NeedsKey")]
    [ChecksPermission(MeepPermissions.SecretsRead, "its key")]
    public sealed class NeedsKey : ASource
    {
        protected override Task RunAsync(ModuleContext context, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [Verb("Quiet")]
    public sealed class Quiet : ASource
    {
        protected override Task RunAsync(ModuleContext context, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    // What one run of a bootstrap pipeline hosting the text saw: each start's readers of secrets and whether the pipeline
    // was running yet, and the errors the host raised.
    internal sealed record Hosted(IReadOnlyList<(string Readers, bool WasRunning)> Starts, IReadOnlyList<string> Errors);

    internal static async Task<Hosted> HostAsync(string text, Func<BuiltPipeline, CancellationToken, ValueTask>? then = null)
    {
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.Path, "test.meep");
        await File.WriteAllTextAsync(path, text);
        var registry = new ModuleRegistry().AddAssembly(CoreModules.Assembly).AddAssembly(RuntimeModules.Assembly).Add(typeof(NeedsKey)).Add(typeof(Quiet));
        var owner = PipelineCredential.Owner("a test built it");
        var starts = new ConcurrentQueue<(string, bool)>();
        var errors = new ConcurrentQueue<string>();
        var builder = new PipelineBuilder("bootstrap", new PipelineOptions { Credential = owner, UnhandledError = e => errors.Enqueue(e.Error) });
        builder.Chain(
            builder.AddSource(() => new Read(new ReadParameters { Path = path })),
            builder.Add(() => new Parse()),
            builder.Add(() => new Build(registry, new PipelineOptions { Credential = owner })),
            builder.Add(() => new Host(starting: async (built, cancellationToken) =>
            {
                starts.Enqueue((string.Join(", ", built.ModulesDeclaring(MeepPermissions.SecretsRead)), built.Pipeline.IsRunning));
                if (then is not null)
                    await then(built, cancellationToken);
            })));
        await using (var pipeline = builder.Build())
            await Wait.For(pipeline.RunAsync());
        return new Hosted([.. starts], [.. errors]);
    }

    [Test]
    public async Task Host_asks_before_the_pipeline_starts_which_of_its_modules_read_secrets()
    {
        var reads = await HostAsync("NeedsKey");
        await Assert.That(reads.Starts.Single().Readers).IsEqualTo("NeedsKey #1");
        await Assert.That(reads.Starts.Single().WasRunning).IsFalse();

        var quiet = await HostAsync("Quiet");
        await Assert.That(quiet.Starts.Single().Readers).IsEqualTo("");
    }

    [Test]
    public async Task A_pipeline_whose_start_fails_isnt_started_or_restarted()
    {
        var hosted = await HostAsync("""
            defaults
                on-error = restart-pipeline after 1ms up to 3 times
            NeedsKey
            """,
            (_, _) => throw new InvalidOperationException("no key today"));

        await Assert.That(hosted.Starts.Count).IsEqualTo(1);
        await Assert.That(hosted.Errors.Single()).Contains("wasn't started: no key today");
    }

    [Test]
    public async Task A_vault_that_wont_open_stops_a_pipeline_that_reads_secrets_but_no_vault_doesnt()
    {
        using var home = new TemporaryFolder();
        var options = new SecretStoreOptions { Home = home.Path, Wrapper = SecretWrapper.Passphrase, Passphrase = _ => ValueTask.FromResult("right"), Iterations = 1_000 };
        await using (var none = new SecretStoreProvider(options))
        {
            var unopened = await HostAsync("NeedsKey", VaultBeforeStart.Opening(none, attempts: 1));
            await Assert.That(unopened.Errors).IsEmpty();
        }

        await (await SecretStore.CreateAsync(options)).DisposeAsync();
        await using var wrong = new SecretStoreProvider(options with { Passphrase = _ => ValueTask.FromResult("wrong") });

        var refused = await HostAsync("NeedsKey", VaultBeforeStart.Opening(wrong, attempts: 1));
        await Assert.That(refused.Errors.Single()).Contains("wasn't started: NeedsKey #1 reads secrets, and the vault couldn't be opened:");

        // A pipeline that reads no secrets doesn't open the vault, so it runs.
        var quiet = await HostAsync("Quiet", VaultBeforeStart.Opening(wrong, attempts: 1));
        await Assert.That(quiet.Errors).IsEmpty();
    }
}
