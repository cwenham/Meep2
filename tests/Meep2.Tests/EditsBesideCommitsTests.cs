using Meep2.Cli;
using Meep2.Plugins;
using Meep2.Tests.Support;

namespace Meep2.Tests;

/// <summary>
/// Editing a running pipeline whose file has been changed in a commit it wasn't loaded from (Q1021): the edit's commit
/// keeps that change, whether it's on the branch that's checked out or the one the edit goes to.
/// </summary>
public class EditsBesideCommitsTests
{
    // Far enough apart for git to merge a change to any of them with a change to another.
    private const string Text = """
        // Ticks, written out.
        Interval 20ms
            WriteLine "a tick" as Ticks

        // Less often.

        Interval 1h
            WriteLine "an hour" as Hours

        // Hardly ever.

        Interval 24h
            WriteLine "a day" as Days

        """;

    private static EditRequest Say(string module, string words, string? branch = null) => new([new EditItem(module, "set", null, $"\"{words}\"")], Branch: branch);

    private static string With(string text, params (string Old, string New)[] changes) =>
        changes.Aggregate(text, (changed, change) => changed.Replace($"\"{change.Old}\"", $"\"{change.New}\"", StringComparison.Ordinal));

    [Test]
    public async Task A_change_committed_since_it_was_loaded_is_still_there_once_pending_is_merged()
    {
        Skip.Unless(GitRepo.Available, "git isn't on this machine.");
        await using var lab = await DaemonLab.StartAsync();
        var file = await StartAsync(lab);
        var loaded = Commit(lab, "main");
        var theirs = Change(lab, file, With(Text, ("a day", "another day")));

        var result = await lab.Client.EditAsync("ticker", Say("Hours", "another hour"));
        var merge = GitRepo.Run(lab.Home, "merge", "-q", "--no-edit", "pending");

        await Assert.That(Commit(lab, "pending~1")).IsEqualTo(loaded); // beside theirs, not on top of it
        await Assert.That(result.Saved!.OtherChanges).IsEqualTo("ticker.meep has been changed in a commit since the running pipeline was loaded from it, so this commit is beside that one. Merging pending merges the two.");
        await Assert.That(merge.Code).IsEqualTo(0);
        await Assert.That(Commit(lab, "main^1")).IsEqualTo(theirs);
        await Assert.That(await File.ReadAllTextAsync(file)).IsEqualTo(With(Text, ("an hour", "another hour"), ("a day", "another day")));
    }

    [Test]
    public async Task A_committed_change_to_the_same_line_is_a_conflict_for_git_and_not_undone()
    {
        Skip.Unless(GitRepo.Available, "git isn't on this machine.");
        await using var lab = await DaemonLab.StartAsync();
        var file = await StartAsync(lab);
        Change(lab, file, With(Text, ("an hour", "their hour")));

        var result = await lab.Client.EditAsync("ticker", Say("Hours", "my hour"));
        var merge = GitRepo.Run(lab.Home, "merge", "-q", "--no-edit", "pending");

        await Assert.That(result.Saved).IsNotNull();
        await Assert.That(merge.Code).IsNotEqualTo(0);
        await Assert.That(await File.ReadAllTextAsync(file)).Contains("their hour").And.Contains("my hour");
    }

    [Test]
    public async Task A_change_someone_committed_to_pending_is_kept_by_the_edits_after_it()
    {
        Skip.Unless(GitRepo.Available, "git isn't on this machine.");
        await using var lab = await DaemonLab.StartAsync();
        var file = await StartAsync(lab);
        var first = await lab.Client.EditAsync("ticker", Say("Ticks", "another tick"));
        var theirs = ChangePending(lab, file, With(Text, ("a tick", "another tick"), ("a day", "another day")));

        var second = await lab.Client.EditAsync("ticker", Say("Hours", "another hour"));
        var third = await lab.Client.EditAsync("ticker", Say("Hours", "one more hour"));
        var source = await lab.Client.SourceAsync("ticker");

        await Assert.That(first.Saved!.OtherChanges).IsNull();
        await Assert.That(second.Saved!.OtherChanges).IsEqualTo("pending has changes to ticker.meep that the running pipeline doesn't, and the edit was merged with them.");
        await Assert.That(third.Saved!.OtherChanges).IsNotNull();
        await Assert.That(Commit(lab, "pending~2")).IsEqualTo(theirs);
        await Assert.That(Pending(lab)).IsEqualTo(With(Text, ("a tick", "another tick"), ("an hour", "one more hour"), ("a day", "another day")).Trim());
        await Assert.That(source.Text).Contains("\"a day\""); // the running pipeline doesn't take it until it's reloaded
    }

    // A restart is the same: the pipeline runs what its file has, and pending still has the edit.
    [Test]
    public async Task An_edit_still_on_pending_isnt_undone_by_the_edits_after_a_reload()
    {
        Skip.Unless(GitRepo.Available, "git isn't on this machine.");
        await using var lab = await DaemonLab.StartAsync();
        await StartAsync(lab);
        await lab.Client.EditAsync("ticker", Say("Days", "another day"));
        await lab.Client.ReloadAsync("ticker", force: true);

        await lab.Client.EditAsync("ticker", Say("Hours", "another hour"));

        await Assert.That(Pending(lab)).IsEqualTo(With(Text, ("an hour", "another hour"), ("a day", "another day")).Trim());
    }

    [Test]
    public async Task An_edit_that_cant_be_merged_with_whats_on_pending_isnt_committed_and_says_so()
    {
        Skip.Unless(GitRepo.Available, "git isn't on this machine.");
        await using var lab = await DaemonLab.StartAsync();
        var file = await StartAsync(lab);
        await lab.Client.EditAsync("ticker", Say("Ticks", "another tick"));
        var theirs = ChangePending(lab, file, With(Text, ("a tick", "another tick"), ("an hour", "their hour")));

        var refused = await lab.Client.EditAsync("ticker", Say("Hours", "my hour"));
        var source = await lab.Client.SourceAsync("ticker");
        var pending = Commit(lab, "pending");
        var elsewhere = await lab.Client.EditAsync("ticker", Say("Hours", "my hour", branch: "mine"));

        await Assert.That(refused.Applied).IsTrue();
        await Assert.That(refused.Saved).IsNull();
        await Assert.That(refused.NotSaved).IsEqualTo("pending has changes to ticker.meep that the running pipeline doesn't, on the same lines as its edits or next to them, so Git can't merge the two. The edit is only in the running pipeline. To commit it apart from them, make it again and name another branch.");
        await Assert.That(source.Text).Contains("my hour");
        await Assert.That(pending).IsEqualTo(theirs);
        await Assert.That(elsewhere.Saved!.Branch).IsEqualTo("mine");
        await Assert.That(GitRepo.Run(lab.Home, "show", "mine:ticker.meep").Output).IsEqualTo(With(Text, ("a tick", "another tick"), ("an hour", "my hour")).Trim());
    }

    [Test]
    public async Task Once_its_reloaded_edits_start_from_whats_checked_out()
    {
        Skip.Unless(GitRepo.Available, "git isn't on this machine.");
        await using var lab = await DaemonLab.StartAsync();
        var file = await StartAsync(lab);
        await lab.Client.EditAsync("ticker", Say("Hours", "another hour"));
        GitRepo.Run(lab.Home, "merge", "-q", "--ff-only", "pending");
        var theirs = Change(lab, file, With(Text, ("an hour", "another hour"), ("a day", "another day")));
        await lab.Client.ReloadAsync("ticker");

        var result = await lab.Client.EditAsync("ticker", Say("Days", "one more day"));

        await Assert.That(result.Saved!.OtherChanges).IsNull();
        await Assert.That(Commit(lab, "pending~1")).IsEqualTo(theirs); // pending had nothing main didn't
        await Assert.That(Pending(lab)).IsEqualTo(With(Text, ("an hour", "another hour"), ("a day", "one more day")).Trim());
    }

    // The pipeline isn't running what the file says, so what it was loaded from is still the commit before.
    [Test]
    public async Task A_committed_change_that_doesnt_load_is_kept()
    {
        Skip.Unless(GitRepo.Available, "git isn't on this machine.");
        await using var lab = await DaemonLab.StartAsync();
        var file = await StartAsync(lab);
        var loaded = Commit(lab, "main");
        Change(lab, file, Text + "\nIntervall 1s\n");

        var refused = await Assert.That(async () => { await lab.Client.ReloadAsync("ticker"); }).Throws<DaemonException>();
        await lab.Client.EditAsync("ticker", Say("Ticks", "another tick"));
        var merge = GitRepo.Run(lab.Home, "merge", "-q", "--no-edit", "pending");

        await Assert.That(refused!.Message).IsEqualTo("ticker's file doesn't load, so it runs as it was.");
        await Assert.That(Commit(lab, "pending~1")).IsEqualTo(loaded);
        await Assert.That(merge.Code).IsEqualTo(0);
        await Assert.That(await File.ReadAllTextAsync(file)).IsEqualTo(With(Text, ("a tick", "another tick")) + "\nIntervall 1s\n");
    }

    [Test]
    public async Task The_meep_command_says_what_else_has_changed_the_file()
    {
        Skip.Unless(GitRepo.Available, "git isn't on this machine.");
        using var home = DaemonLab.ShortFolder(); // where the command looks for the daemon's socket
        var options = new PluginOptions { Home = home.Path };
        await using var lab = await DaemonLab.StartAsync(o => o with { Plugins = options, SocketPath = null });
        var file = await StartAsync(lab);
        Change(lab, file, With(Text, ("a day", "another day")));
        var output = new SharedText();
        var error = new SharedText();

        var code = await Wait.For(MeepCommand.RunAsync(["edit", "ticker", "Hours", "set", "\"another hour\""], output, error, options, CancellationToken.None));

        await Assert.That(error.ToString()).IsEqualTo("");
        await Assert.That(code).IsEqualTo(0);
        await Assert.That(output.ToString()).Contains("Committed to pending as ").And.Contains($"Merging pending merges the two.{Environment.NewLine}");
    }

    // Runs ticker.meep from a repository in the lab's folder.
    private static async Task<string> StartAsync(DaemonLab lab)
    {
        var file = lab.Write("ticker.meep", Text);
        GitRepo.Init(lab.Home);
        await lab.Client.StartAsync(file);
        return file;
    }

    // Saves the file and commits it, as its user might without reloading the pipeline, and returns the commit.
    private static string Change(DaemonLab lab, string file, string text)
    {
        File.WriteAllText(file, text);
        GitRepo.Run(lab.Home, "commit", "-q", "-a", "-m", "Theirs");
        return Commit(lab, "HEAD");
    }

    private static string ChangePending(DaemonLab lab, string file, string text)
    {
        GitRepo.Run(lab.Home, "switch", "-q", "pending");
        var commit = Change(lab, file, text);
        GitRepo.Run(lab.Home, "switch", "-q", "main");
        return commit;
    }

    private static string Commit(DaemonLab lab, string revision) => GitRepo.Run(lab.Home, "rev-parse", revision).Output;

    private static string Pending(DaemonLab lab) => GitRepo.Run(lab.Home, "show", "pending:ticker.meep").Output;
}
