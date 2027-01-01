using System.Text;
using Meep2.Cli;
using Meep2.Daemon;
using Meep2.Plugins;
using Meep2.Tests.Support;

namespace Meep2.Tests;

/// <summary>
/// Editing a running pipeline whose file someone has changed since it was loaded (Q1020): the edit is made to the
/// running pipeline, and their file is left as they saved it.
/// </summary>
public class FileChangedSinceLoadedTests
{
    private const string Ticker = """
        // Ticks, written out.
        Interval 20ms
            WriteLine "tick {msg.Count}"
        """;

    // What someone saved from their editor while it ran.
    private const string Theirs = """
        // Ticks, written out. Slower, or the log fills up.
        Interval 50ms
            WriteLine "tick {msg.Count}"
        """;

    private static readonly EditRequest s_tock = Write("tock");

    private static EditRequest Write(string word, bool save = true) =>
        new([new EditItem("WriteLine", "set", null, $"\"{word} {{msg.Count}}\"")], Save: save);

    private static string With(string text, string word) => text.Replace("tick {", word + " {", StringComparison.Ordinal);

    [Test]
    public async Task An_edit_leaves_a_file_that_has_changed_as_it_is_and_says_so()
    {
        await using var lab = await DaemonLab.StartAsync();
        var file = lab.Write("ticker.meep", Ticker);
        await lab.Client.StartAsync(file);
        File.WriteAllText(file, Theirs);

        var result = await lab.Client.EditAsync("ticker", s_tock);
        var source = await lab.Client.SourceAsync("ticker");

        await Assert.That(await File.ReadAllTextAsync(file)).IsEqualTo(Theirs);
        await Assert.That(result.Applied).IsTrue();
        await Assert.That(result.WrittenTo).IsNull();
        await Assert.That(result.NotSaved).IsEqualTo($"{file} has changed since ticker was loaded from it. Writing the edit would undo that, so it's only in the running pipeline. To keep both, make the edit in the file as well, then: meep reload ticker --force");
        await Assert.That(source.Text).IsEqualTo(With(Ticker, "tock"));
        await Assert.That(source.Edited).IsTrue();
    }

    [Test]
    public async Task A_reload_then_warns_and_once_its_forced_edits_are_written_again()
    {
        await using var lab = await DaemonLab.StartAsync();
        var file = lab.Write("ticker.meep", Ticker);
        await lab.Client.StartAsync(file);
        File.WriteAllText(file, Theirs);
        await lab.Client.EditAsync("ticker", s_tock);

        var warned = await Assert.That(async () => { await lab.Client.ReloadAsync("ticker"); }).Throws<DaemonException>();
        File.WriteAllText(file, With(Theirs, "tock")); // as it's told to, to keep both
        await lab.Client.ReloadAsync("ticker", force: true);
        var next = await lab.Client.EditAsync("ticker", Write("tack"));

        await Assert.That(warned!.Message).Contains("would undo edits made through meep edit that aren't in the file");
        await Assert.That(next.WrittenTo).IsEqualTo(file);
        await Assert.That(await File.ReadAllTextAsync(file)).IsEqualTo(With(Theirs, "tack"));
    }

    [Test]
    public async Task A_file_changed_after_an_edit_was_written_to_it_is_left_as_it_is()
    {
        await using var lab = await DaemonLab.StartAsync();
        var file = lab.Write("ticker.meep", Ticker);
        await lab.Client.StartAsync(file);

        var first = await lab.Client.EditAsync("ticker", s_tock);
        var theirs = With(Theirs, "tock");
        File.WriteAllText(file, theirs);
        var second = await lab.Client.EditAsync("ticker", Write("tack"));

        await Assert.That(first.WrittenTo).IsEqualTo(file);
        await Assert.That(second.WrittenTo).IsNull();
        await Assert.That(await File.ReadAllTextAsync(file)).IsEqualTo(theirs);
    }

    // The file was read, but the pipeline isn't running what it said, so it isn't what the pipeline was loaded from.
    [Test]
    public async Task A_change_that_doesnt_load_is_left_as_it_is()
    {
        await using var lab = await DaemonLab.StartAsync();
        var file = lab.Write("ticker.meep", Ticker);
        await lab.Client.StartAsync(file);
        const string Unfinished = Theirs + "\n    Wher msg.Count >";
        File.WriteAllText(file, Unfinished);

        var refused = await Assert.That(async () => { await lab.Client.ReloadAsync("ticker"); }).Throws<DaemonException>();
        var result = await lab.Client.EditAsync("ticker", s_tock);

        await Assert.That(refused!.Message).IsEqualTo("ticker's file doesn't load, so it runs as it was.");
        await Assert.That(result.Applied).IsTrue();
        await Assert.That(result.NotSaved).IsNotNull();
        await Assert.That(await File.ReadAllTextAsync(file)).IsEqualTo(Unfinished);
    }

    // The edit comes before the watcher has let the file settle, unless this machine is very busy, and then it's made to
    // what was reloaded. Either way the file keeps what was saved in it, and the edit is running.
    [Test]
    public async Task A_change_a_watched_pipeline_hasnt_taken_yet_is_left_as_it_is()
    {
        await using var lab = await DaemonLab.StartAsync();
        var file = lab.Write("ticker.meep", Ticker);
        await lab.Client.StartAsync(file, developerMode: false, watch: true);

        File.WriteAllText(file, Theirs);
        await lab.Client.EditAsync("ticker", s_tock);
        await Task.Delay(4 * PipelineWatcher.Settle);
        var source = await lab.Client.SourceAsync("ticker");

        await Assert.That(await File.ReadAllTextAsync(file)).Contains("Slower, or the log fills up.");
        await Assert.That(source.Text).Contains("tock {");
    }

    [Test]
    public async Task Edits_that_werent_saved_go_into_the_file_with_the_next_that_is()
    {
        await using var lab = await DaemonLab.StartAsync();
        var file = lab.Write("ticker.meep", Ticker);
        await lab.Client.StartAsync(file);

        await lab.Client.EditAsync("ticker", new EditRequest([new EditItem("Interval", "set", null, "30ms")], Save: false));
        var result = await lab.Client.EditAsync("ticker", s_tock);
        var source = await lab.Client.SourceAsync("ticker");

        await Assert.That(result.WrittenTo).IsEqualTo(file); // it's the file that hasn't changed, not the pipeline
        await Assert.That(await File.ReadAllTextAsync(file)).IsEqualTo(With(Ticker, "tock").Replace("20ms", "30ms", StringComparison.Ordinal));
        await Assert.That(source.Edited).IsFalse();
    }

    [Test]
    public async Task Edits_that_werent_saved_dont_hide_a_change_to_the_file()
    {
        await using var lab = await DaemonLab.StartAsync();
        var file = lab.Write("ticker.meep", Ticker);
        await lab.Client.StartAsync(file);

        await lab.Client.EditAsync("ticker", Write("tack", save: false));
        File.WriteAllText(file, Theirs);
        var result = await lab.Client.EditAsync("ticker", s_tock);

        await Assert.That(result.WrittenTo).IsNull();
        await Assert.That(await File.ReadAllTextAsync(file)).IsEqualTo(Theirs);
    }

    [Test]
    public async Task Line_endings_are_part_of_what_someone_saved()
    {
        await using var lab = await DaemonLab.StartAsync();
        var windows = Ticker.Replace("\n", "\r\n", StringComparison.Ordinal);
        var file = lab.Write("ticker.meep", Ticker);
        await lab.Client.StartAsync(file);
        File.WriteAllText(file, windows);

        var changed = await lab.Client.EditAsync("ticker", s_tock);
        var left = await File.ReadAllTextAsync(file);
        await lab.Client.ReloadAsync("ticker", force: true);
        var written = await lab.Client.EditAsync("ticker", s_tock);

        await Assert.That(changed.WrittenTo).IsNull();
        await Assert.That(left).IsEqualTo(windows);
        await Assert.That(written.WrittenTo).IsEqualTo(file);
        await Assert.That(await File.ReadAllTextAsync(file)).IsEqualTo(With(windows, "tock"));
    }

    // It says how the text is kept, and isn't any of it.
    [Test]
    public async Task A_byte_order_mark_alone_isnt_a_change()
    {
        await using var lab = await DaemonLab.StartAsync();
        var file = lab.Write("ticker.meep", Ticker);
        await lab.Client.StartAsync(file);
        File.WriteAllText(file, Ticker, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        var result = await lab.Client.EditAsync("ticker", s_tock);

        await Assert.That(result.WrittenTo).IsEqualTo(file);
        await Assert.That(await File.ReadAllTextAsync(file)).IsEqualTo(With(Ticker, "tock"));
    }

    // An edit changes only the pipeline's own file, so there's nothing of the included one to lose.
    [Test]
    public async Task A_change_to_an_included_file_doesnt_keep_an_edit_out_of_the_pipelines_own()
    {
        await using var lab = await DaemonLab.StartAsync();
        var included = lab.Write("shared.meep", "template Loud\n    WriteLine \"loud\"\n");
        const string Including = "#include \"shared.meep\"\n" + Ticker;
        var file = lab.Write("ticker.meep", Including);
        await lab.Client.StartAsync(file);
        const string Changed = "template Loud\n    WriteLine \"louder\"\n";
        File.WriteAllText(included, Changed);

        var result = await lab.Client.EditAsync("ticker", s_tock);

        await Assert.That(result.WrittenTo).IsEqualTo(file);
        await Assert.That(await File.ReadAllTextAsync(file)).IsEqualTo(With(Including, "tock"));
        await Assert.That(await File.ReadAllTextAsync(included)).IsEqualTo(Changed);
    }

    [Test]
    public async Task A_file_that_has_gone_is_written_again()
    {
        await using var lab = await DaemonLab.StartAsync();
        var file = lab.Write("ticker.meep", Ticker);
        await lab.Client.StartAsync(file);
        File.Delete(file);

        var result = await lab.Client.EditAsync("ticker", s_tock);

        await Assert.That(result.WrittenTo).IsEqualTo(file);
        await Assert.That(await File.ReadAllTextAsync(file)).IsEqualTo(With(Ticker, "tock"));
    }

    [Test]
    public async Task The_meep_command_says_why_an_edit_isnt_in_the_file()
    {
        using var home = DaemonLab.ShortFolder(); // where the command looks for the daemon's socket
        var options = new PluginOptions { Home = home.Path };
        await using var lab = await DaemonLab.StartAsync(o => o with { Plugins = options, SocketPath = null });
        var file = lab.Write("ticker.meep", Ticker);
        await lab.Client.StartAsync(file);
        File.WriteAllText(file, Theirs);
        var output = new SharedText();
        var error = new SharedText();

        var code = await Wait.For(MeepCommand.RunAsync(["edit", "ticker", "WriteLine", "set", "\"tock\""], output, error, options, CancellationToken.None));

        await Assert.That(error.ToString()).IsEqualTo("");
        await Assert.That(code).IsEqualTo(0); // the edit was made
        await Assert.That(output.ToString()).Contains($"Not saved: {file} has changed since ticker was loaded from it.");
    }

    // A commit goes to pending and never to the working tree, and git merges what it holds with what's there.
    [Test]
    public async Task In_a_repository_a_change_that_isnt_committed_is_kept_and_merges_with_the_edit()
    {
        Skip.Unless(GitRepo.Available, "git isn't on this machine.");
        const string Long = Ticker + "\n\n// Other things.\n\nInterval 1h\n    WriteLine \"an hour\" as Hourly\n";
        await using var lab = await DaemonLab.StartAsync();
        var file = lab.Write("ticker.meep", Long);
        GitRepo.Init(lab.Home);
        await lab.Client.StartAsync(file);
        var theirs = Long.Replace("// Ticks, written out.", "// Ticks. Mine.", StringComparison.Ordinal);
        File.WriteAllText(file, theirs);

        var result = await lab.Client.EditAsync("ticker", new EditRequest([new EditItem("Hourly", "set", null, "\"another hour\"")]));
        var left = await File.ReadAllTextAsync(file);
        var early = GitRepo.Run(lab.Home, "merge", "-q", "pending");
        var kept = await File.ReadAllTextAsync(file);
        GitRepo.Run(lab.Home, "commit", "-q", "-a", "-m", "Mine");
        var merge = GitRepo.Run(lab.Home, "merge", "-q", "--no-edit", "pending");

        await Assert.That(result.Saved).IsNotNull();
        await Assert.That(left).IsEqualTo(theirs);
        await Assert.That(early.Code).IsNotEqualTo(0); // git won't merge over a file that's been changed
        await Assert.That(kept).IsEqualTo(theirs);
        await Assert.That(merge.Code).IsEqualTo(0);
        await Assert.That(await File.ReadAllTextAsync(file)).IsEqualTo(theirs.Replace("\"an hour\"", "\"another hour\"", StringComparison.Ordinal));
    }
}
