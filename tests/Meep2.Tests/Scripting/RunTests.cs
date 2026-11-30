using Meep2.Modules;
using Meep2.SDK.Messages;
using Meep2.Tests.Support;

namespace Meep2.Tests.Scripting;

/// <summary>The Run verb, the limits on scripts, and closing them (scripts, step 5).</summary>
public class RunTests
{
    private static IReadOnlyList<string> Texts(TestRun run, string module = "Sink") => [.. run.At(module).Where(m => m is not ErrorMessage).Select(m => m.ToText())];

    private static string Error(TestRun run, string module = "Failed") => run.At(module).OfType<ErrorMessage>().Single().Error;

    [Test]
    public async Task Run_emits_what_its_script_returns_and_nothing_for_nil()
    {
        var run = await TestRun.Start("""
            Numbers to=3
                Run lua'if msg.Value == 2 then return nil end return msg.Value * 10'
                    Sink as Numbers
                Run lua'return { n = msg.Value, odd = msg.Value % 2 == 1, tags = { "a", "b" } }'
                    Sink as Tables
                Run lua'if msg.Value > 1 then return msg end'
                    Sink as Passed
            """);

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(Texts(run, "Numbers")).IsEquivalentTo(["10", "30"]);
        await Assert.That(run.At("Tables").OfType<JsonMessage>().First().Value.GetProperty("tags")[1].GetString()).IsEqualTo("b");
        await Assert.That(run.At("Passed").OfType<Number>().Select(n => n.Value)).IsEquivalentTo([2, 3]);
    }

    [Test]
    public async Task Run_wont_emit_another_message_or_an_object()
    {
        var run = await TestRun.Start("""
            Numbers to=1
                Run lua'return { inner = msg }'
                    Sink as Failed @errors
            """);

        await Assert.That(Error(run)).Contains("a message can't go inside another");
    }

    [Test]
    public async Task Holds_on_Runs_line_is_for_the_script_written_there()
    {
        using var folder = new TemporaryFolder();
        File.WriteAllText(Path.Combine(folder.Path, "a.txt"), "hello");

        var run = await TestRun.Start($"""
            Numbers to=1
                Run holds="meep.files.read:{folder.Path}/**"
                    script = lua:
                        return meep.read("{folder.Path}/a.txt")
                    Sink
            """);
        var named = await TestRun.Start("""
            script Mine lua
                return 1
            Numbers to=1
                Run Mine holds="meep.files.read"
            """, run: false);

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(Texts(run)).IsEquivalentTo(["hello"]);
        await Assert.That(named.Diagnostics).Contains("Mine has its own holds=, on its own line");
    }

    [Test]
    public async Task Limits_come_from_Runs_line_then_the_pipelines_defaults()
    {
        var run = await TestRun.Start("""
            defaults
                script-timeout = 5s
            script Spin lua
                while true do end
            Numbers to=1
                Run Spin timeout=100ms
                    Sink as Failed @errors
                Run lua'return string.rep("x", 4 * 1024 * 1024)' memory=2 * 1024 * 1024
                    Sink as Big @errors
            """);

        await Assert.That(Error(run)).Contains("ran for longer than its time limit of 100 ms");
        await Assert.That(Error(run, "Big")).Contains("memory limit of 2 MB");
    }

    [Test]
    public async Task Limits_above_the_ceiling_or_below_the_least_are_refused()
    {
        var defaults = await TestRun.Start("defaults\n    script-timeout = 1m\nNumbers to=1\n", run: false);
        var line = await TestRun.Start("Numbers to=1\n    Run lua'return 1' memory=1024 * 1024 * 1024\n", run: false);
        var small = await TestRun.Start("Numbers to=1\n    Run lua'return 1' memory=1024\n", run: false);

        await Assert.That(defaults.Diagnostics).Contains("A script may run for at most 10 s on this machine, not 60 s.");
        await Assert.That(line.Diagnostics).Contains("A script may use at most 256 MB on this machine, not 1024 MB.");
        await Assert.That(small.Diagnostics).Contains("at least 1,048,576 (1 MB)");
    }

    [Test]
    public async Task A_pipeline_closes_its_scripts_when_it_finishes()
    {
        KeepScript.Kept.Clear();
        var run = await TestRun.Start("""
            Numbers to=1
                KeepScript lua'return 1'
            """);

        await Assert.That(run.Diagnostics).IsEmpty();
        var script = KeepScript.Kept.Single();
        await Assert.That(() => script.Run(null, null)).Throws<ObjectDisposedException>();
    }
}
