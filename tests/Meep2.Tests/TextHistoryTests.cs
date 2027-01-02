using Meep2.Git;
using Meep2.Tests.Support;

namespace Meep2.Tests;

/// <summary>
/// Where an edit's commit goes, from where the running pipeline's text came from (<see cref="TextHistory"/>, Q1021):
/// whatever has happened in the repository meanwhile, nobody's change to the file is undone.
/// </summary>
public class TextHistoryTests
{
    // Far enough apart for git to merge a change to any of them with a change to another.
    private const string Text = "Interval 1s\n\n// Less often.\n\nInterval 1h\n\n// Hardly ever. Café.\n\nInterval 24h\n";
    private static readonly string s_edited = Text.Replace("1h", "2h", StringComparison.Ordinal);
    private static readonly string s_editedAgain = Text.Replace("1h", "3h", StringComparison.Ordinal);

    private static string Theirs(string text) => text.Replace("24h", "48h", StringComparison.Ordinal);

    [Test]
    public async Task A_commit_that_leaves_the_file_alone_is_what_an_edit_starts_from()
    {
        using var lab = new Lab();
        File.WriteAllText(Path.Combine(lab.Folder, "other.txt"), "Something else");
        var theirs = lab.Commit();

        var edit = await lab.EditAsync(s_edited);

        await Assert.That(edit.OtherChanges).IsNull();
        await Assert.That(lab.Git("rev-parse", "pending~1")).IsEqualTo(theirs);
    }

    [Test]
    public async Task Changes_the_pipeline_was_loaded_with_arent_someone_elses_once_theyre_committed()
    {
        using var lab = new Lab(saved: Theirs(Text));
        var committed = lab.Commit();

        var edit = await lab.EditAsync(Theirs(s_edited));

        await Assert.That(edit.OtherChanges).IsNull();
        await Assert.That(lab.Git("rev-parse", "pending~1")).IsEqualTo(committed);
        await Assert.That(lab.On("pending")).IsEqualTo(Theirs(s_edited));
    }

    // The second edit changes what the first did, which is no conflict, since the pipeline's text came from the first.
    [Test]
    public async Task Edits_go_on_from_one_thats_been_merged_when_pending_has_been_deleted()
    {
        using var lab = new Lab();
        var first = await lab.EditAsync(s_edited);
        lab.Git("merge", "-q", "--ff-only", "pending");
        lab.Git("branch", "-q", "-d", "pending");
        lab.Write(Theirs(s_edited));
        lab.Commit();

        var second = await lab.EditAsync(s_editedAgain);
        var merge = lab.Merge();

        await Assert.That(second.OtherChanges).IsNotNull();
        await Assert.That(lab.Git("rev-parse", $"{second.Sha}~1")).IsEqualTo(first.Sha);
        await Assert.That(merge).IsEqualTo(0);
        await Assert.That(lab.On("main")).IsEqualTo(Theirs(s_editedAgain));
    }

    [Test]
    public async Task An_edit_thats_been_reverted_isnt_brought_back_by_the_next()
    {
        using var lab = new Lab();
        await lab.EditAsync(s_edited);
        lab.Git("merge", "-q", "--ff-only", "pending");
        lab.Git("branch", "-q", "-d", "pending");
        lab.Git("revert", "--no-edit", "HEAD");

        await lab.EditAsync(Theirs(s_edited)); // a change to something else, while the pipeline still runs the first
        var merge = lab.Merge();

        await Assert.That(merge).IsEqualTo(0);
        await Assert.That(lab.On("main")).IsEqualTo(Theirs(Text));
    }

    [Test]
    public async Task An_edit_thats_been_squashed_into_main_is_known_by_its_text()
    {
        using var lab = new Lab();
        await lab.EditAsync(s_edited);
        lab.Git("merge", "-q", "--squash", "pending");
        var squashed = lab.Commit();
        lab.Git("branch", "-q", "-D", "pending");

        var second = await lab.EditAsync(s_editedAgain);

        await Assert.That(second.OtherChanges).IsNull();
        await Assert.That(lab.Git("rev-parse", "pending~1")).IsEqualTo(squashed);
        await Assert.That(lab.On("pending")).IsEqualTo(s_editedAgain);
    }

    [Test]
    public async Task An_edit_dropped_from_pending_is_committed_again_with_the_next()
    {
        using var lab = new Lab();
        var first = await lab.EditAsync(s_edited);
        await lab.EditAsync(s_editedAgain);
        lab.Git("branch", "-f", "pending", first.Sha);

        var third = await lab.EditAsync(Theirs(s_editedAgain)); // the pipeline still runs what was dropped

        await Assert.That(third.OtherChanges).IsNull();
        await Assert.That(lab.Git("rev-parse", "pending~1")).IsEqualTo(first.Sha);
        await Assert.That(lab.On("pending")).IsEqualTo(Theirs(s_editedAgain));
    }

    // Starting beside it would bring the other branch's commits along.
    [Test]
    public async Task With_another_branch_checked_out_an_edit_is_merged_with_what_it_has()
    {
        using var lab = new Lab();
        lab.Git("switch", "-q", "-c", "feature");
        lab.Write(Text.Replace("1s", "5s", StringComparison.Ordinal));
        lab.Commit();
        lab.Load();
        lab.Git("switch", "-q", "main");
        lab.Write(Theirs(Text));
        var main = lab.Commit();

        var edit = await lab.EditAsync(s_edited.Replace("1s", "5s", StringComparison.Ordinal));

        await Assert.That(edit.OtherChanges).IsEqualTo("main has changes to ticker.meep that the running pipeline doesn't, and the edit was merged with them.");
        await Assert.That(lab.Git("rev-parse", "pending~1")).IsEqualTo(main);
        await Assert.That(lab.On("pending")).IsEqualTo(Theirs(s_edited));
    }

    [Test]
    public async Task With_another_branch_checked_out_an_edit_that_cant_be_merged_says_what_to_do()
    {
        using var lab = new Lab();
        lab.Git("switch", "-q", "-c", "feature");
        lab.Write(Theirs(Text));
        lab.Commit();
        lab.Load();
        lab.Git("switch", "-q", "main");
        lab.Write(s_editedAgain);
        lab.Commit();

        var refused = await Assert.That(async () => { await lab.EditAsync(Theirs(s_edited)); }).Throws<PendingBranchException>();

        await Assert.That(refused!.Message).IsEqualTo("main has changes to ticker.meep that the running pipeline doesn't, on the same lines as its edits or next to them, so Git can't merge the two. The edit is only in the running pipeline. To keep both, make the edit in the file as well, then reload the pipeline.");
        await Assert.That(lab.Git("branch", "--list", "pending")).IsEqualTo("");
    }

    [Test]
    public async Task A_file_first_committed_with_a_change_is_merged_with()
    {
        using var lab = new Lab(committed: false);
        lab.Write(Theirs(Text));
        var theirs = lab.Commit();

        var edit = await lab.EditAsync(s_edited);

        await Assert.That(edit.OtherChanges).IsNotNull();
        await Assert.That(lab.Git("rev-parse", "pending~1")).IsEqualTo(theirs);
        await Assert.That(lab.On("pending")).IsEqualTo(Theirs(s_edited));
    }

    [Test]
    public async Task A_file_thats_been_renamed_gets_the_edit_under_its_new_name()
    {
        using var lab = new Lab();
        lab.Git("mv", "ticker.meep", "clock.meep");
        lab.Commit();

        await lab.EditAsync(s_edited);
        var merge = lab.Merge();

        await Assert.That(merge).IsEqualTo(0);
        await Assert.That(File.Exists(lab.File)).IsFalse();
        await Assert.That(await System.IO.File.ReadAllTextAsync(Path.Combine(lab.Folder, "clock.meep"))).IsEqualTo(s_edited);
    }

    [Test]
    public async Task A_file_deleted_on_pending_is_written_again()
    {
        using var lab = new Lab();
        await lab.EditAsync(s_edited);
        lab.Git("switch", "-q", "pending");
        lab.Git("rm", "-q", "ticker.meep");
        lab.Commit();
        lab.Git("switch", "-q", "main");

        var edit = await lab.EditAsync(s_editedAgain);

        await Assert.That(edit.OtherChanges).IsNull();
        await Assert.That(lab.On("pending")).IsEqualTo(s_editedAgain);
    }

    [Test]
    public async Task Line_endings_and_a_last_line_without_one_are_kept()
    {
        using var lab = new Lab(saved: Text.ReplaceLineEndings("\r\n").TrimEnd());
        lab.Commit();
        lab.Load();
        await lab.EditAsync(s_edited.ReplaceLineEndings("\r\n").TrimEnd());
        var both = Theirs(s_edited).ReplaceLineEndings("\r\n").TrimEnd();
        lab.ChangePending(both);

        await lab.EditAsync(s_editedAgain.ReplaceLineEndings("\r\n").TrimEnd());

        await Assert.That(lab.On("pending")).IsEqualTo(both.Replace("2h", "3h", StringComparison.Ordinal));
    }

    [Test]
    public async Task A_change_committed_to_the_file_while_an_edit_is_being_signed_is_merged_with()
    {
        Skip.Unless(HeldSigning.Available, "git or mkfifo isn't on this machine.");
        using var lab = new Lab();
        var first = await lab.EditAsync(s_edited);
        using var signing = HeldSigning.In(lab.Folder);

        var edit = lab.EditAsync(s_editedAgain);
        await Wait.For(signing.Begun);
        var theirs = lab.ChangePending(Theirs(s_edited));
        signing.LetGo();
        var made = await Wait.For(edit);

        await Assert.That(made.OtherChanges).IsNotNull();
        await Assert.That(lab.Git("rev-parse", "pending~1")).IsEqualTo(theirs);
        await Assert.That(lab.Git("rev-parse", "pending~2")).IsEqualTo(first.Sha);
        await Assert.That(lab.On("pending")).IsEqualTo(Theirs(s_editedAgain));
    }

    [Test]
    public async Task Whats_checked_out_is_known_in_a_worktree_and_nowhere_outside_a_repository()
    {
        using var lab = new Lab();
        using var beside = new TemporaryFolder();
        var tree = Path.Combine(beside.Path, "tree");
        lab.Git("worktree", "add", "-q", "-b", "elsewhere", tree);
        lab.Write(Theirs(Text));
        var main = lab.Commit();
        var empty = Directory.CreateDirectory(Path.Combine(beside.Path, "empty")).FullName;
        GitRepo.Run(empty, "init", "-q");

        await Assert.That(TextHistory.CheckedOut(lab.File)).IsEqualTo(main);
        await Assert.That(TextHistory.CheckedOut(Path.Combine(tree, "ticker.meep"))).IsEqualTo(lab.Git("rev-parse", "elsewhere")).And.IsNotEqualTo(main);
        await Assert.That(TextHistory.CheckedOut(Path.Combine(empty, "ticker.meep"))).IsNull();
        await Assert.That(TextHistory.CheckedOut(Path.Combine(beside.Path, "ticker.meep"))).IsNull();
    }

    // A repository with ticker.meep in it, and a pipeline loaded from that.
    private sealed class Lab : IDisposable
    {
        private readonly TemporaryFolder _folder = new();
        private TextHistory _history = null!;

        /// <param name="saved">What the file has when it's loaded, if that isn't what's committed.</param>
        /// <param name="committed">Whether the file is in the first commit.</param>
        public Lab(string? saved = null, bool committed = true)
        {
            Skip.Unless(GitRepo.Available, "git isn't on this machine.");
            System.IO.File.WriteAllText(Path.Combine(Folder, "readme.txt"), "A repository");
            if (committed)
                Write(Text);
            GitRepo.Init(Folder);
            Write(saved ?? Text);
            Load();
        }

        public string Folder => _folder.Path;

        public string File => Path.Combine(Folder, "ticker.meep");

        public void Load() => _history = new TextHistory(TextHistory.CheckedOut(File), System.IO.File.ReadAllText(File));

        public void Write(string text) => System.IO.File.WriteAllText(File, text);

        public Task<PendingCommit> EditAsync(string text) => PendingBranch.CommitAsync(File, text, "Edit", history: _history);

        public string Git(params string[] arguments) => GitRepo.Run(Folder, arguments) is (0, var output) ? output : throw new InvalidOperationException($"git {string.Join(' ', arguments)} failed");

        /// <summary>Commits everything in the folder, and returns the commit.</summary>
        public string Commit()
        {
            Git("add", "-A");
            Git("commit", "-q", "-m", "Theirs");
            return Git("rev-parse", "HEAD");
        }

        public string ChangePending(string text)
        {
            Git("switch", "-q", "pending");
            Write(text);
            var commit = Commit();
            Git("switch", "-q", "main");
            return commit;
        }

        /// <summary>Merges pending into what's checked out, returning git's exit code.</summary>
        public int Merge() => GitRepo.Run(Folder, "merge", "-q", "--no-edit", "pending").Code;

        /// <summary>The file's text on a branch.</summary>
        public string On(string branch) => PendingBranch.Read(File, branch)!;

        public void Dispose() => _folder.Dispose();
    }
}
