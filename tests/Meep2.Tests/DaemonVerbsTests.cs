using Meep2.Client;
using Meep2.Meeplang.Loading;
using Meep2.Modules;
using Meep2.Runtime;
using Meep2.Shared;
using Meep2.Tests.Support;

namespace Meep2.Tests;

/// <summary>
/// <c>GET /verbs</c>: the verbs a daemon's own build has, and those a pipeline has with its plugins, so an app shows
/// a host's verbs rather than its own copy of Meep's.
/// </summary>
public sealed class DaemonVerbsTests
{
    [Test]
    public async Task A_daemon_gives_its_own_builds_verbs()
    {
        await using var lab = await DaemonLab.StartAsync();

        var verbs = await lab.Client.VerbsAsync();

        var own = VerbCatalogue.Describe(new ModuleRegistry().AddAssembly(CoreModules.Assembly).AddAssembly(RuntimeModules.Assembly));
        await Assert.That(verbs.Select(v => $"{v.Verb}.{v.Inflection}")).IsEquivalentTo(own.Select(v => $"{v.Verb}.{v.Inflection}"));
        var fetch = verbs.Single(v => v is { Verb: "Fetch", Inflection: "HTTP" });
        await Assert.That(fetch.Parameters[0].Description).IsEqualTo("The address to fetch, worked out for each message.");
        await Assert.That(fetch.Emits.Select(e => e.Type)).Contains("HttpResponse");
        // Where it's written, without the path on the machine that built it.
        await Assert.That(fetch.Source!.Path).IsEqualTo("src/Meep2.Modules/Fetch.cs");
        await Assert.That(fetch.Source.Handler ?? 0).IsGreaterThan(fetch.Source.Line);
        await Assert.That(verbs.All(v => v.Source?.File is null)).IsTrue();
    }

    [Test]
    public async Task A_pipelines_verbs_have_its_plugins_until_it_ends()
    {
        await using var lab = await DaemonLab.StartAsync();
        using var plugins = new PluginLab();
        var dll = Path.Combine(plugins.CopyPlugin("shout", key: null), "Meep2.TestPlugin.dll");
        await lab.Client.StartAsync(lab.Write("shout.meep", $"""
            #plugin "{dll}"
            Interval 1h
                Shout "tick"
            """), developerMode: true);
        await lab.Client.StartAsync(lab.Write("once.meep", """
            defaults
                keep-finished = 1h
            Interval 10ms count=1
                WriteLine "once"
            """));
        await Wait.Until(async () => (await lab.Client.ListAsync()).Any(p => p.Name == "once" && p.Ended is not null));

        var core = await lab.Client.VerbsAsync();
        var used = await lab.Client.VerbsAsync("shout");
        var ended = await Assert.That(async () => { await lab.Client.VerbsAsync("once"); }).Throws<DaemonException>();
        var unknown = await Assert.That(async () => { await lab.Client.VerbsAsync("whisper"); }).Throws<DaemonException>();

        await Assert.That(core.Any(v => v.Verb == "Shout")).IsFalse();
        await Assert.That(used.Count).IsEqualTo(core.Count + 2);
        await Assert.That(used.Single(v => v.Verb == "Shout").Plugin).IsNotNull();
        await Assert.That(ended!.Status).IsEqualTo(409);
        await Assert.That(ended.Message).IsEqualTo("once has ended, and its verbs went with it.");
        await Assert.That(unknown!.Status).IsEqualTo(404);
    }
}
