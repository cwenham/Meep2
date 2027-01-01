using Meep2.Daemon;
using Meep2.Git;
using Meep2.Tests.Support;

namespace Meep2.Tests;

/// <summary>
/// Commits to one repository's <c>pending</c> made at the same moment, by Meep and by others: each goes on top of the one
/// before it, so every commit said to be made is on the branch.
/// </summary>
public class PendingBranchTests
{
    private const int Files = 6;

    // Each commit runs ssh-keygen, which on a busy machine is a second or two, and they're made one after another.
    private static readonly TimeSpan s_forAll = TimeSpan.FromMinutes(1);

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Commits_made_at_once_are_all_on_pending(bool pendingExists)
    {
        Skip.Unless(GitRepo.Available, "git isn't on this machine.");
        using var folder = new TemporaryFolder();
        var files = Pipelines(folder.Path);
        GitRepo.Init(folder.Path);
        if (pendingExists)
            await PendingBranch.CommitAsync(files[0], "Interval 9s\n", "The first");
        var before = CommitsOn(folder.Path);

        var commits = await AllAtOnce(files);

        await Assert.That(CommitsOn(folder.Path).Except(before)).IsEquivalentTo(commits.Select(c => c.Sha));
        await Assert.That(TextsOn(folder.Path)).IsEqualTo(TextsCommitted);
        await Assert.That(GitRepo.Run(folder.Path, "log", "--format=%G?", "main..pending").Output.Split('\n').Distinct()).IsEquivalentTo(["G"]); // all signed
    }

    [Test]
    public async Task Commits_made_at_once_from_two_working_trees_of_a_repository_are_all_on_pending()
    {
        Skip.Unless(GitRepo.Available, "git isn't on this machine.");
        using var folder = new TemporaryFolder();
        using var beside = new TemporaryFolder();
        var files = Pipelines(folder.Path);
        GitRepo.Init(folder.Path);
        var other = Path.Combine(beside.Path, "other");
        GitRepo.Run(folder.Path, "worktree", "add", "-q", "-b", "other", other);

        var commits = await AllAtOnce([.. files.Select((file, i) => i % 2 == 0 ? file : Path.Combine(other, Path.GetFileName(file)))]);

        await Assert.That(CommitsOn(folder.Path)).IsEquivalentTo(commits.Select(c => c.Sha));
        await Assert.That(TextsOn(folder.Path)).IsEqualTo(TextsCommitted);
    }

    [Test]
    public async Task Working_trees_of_one_repository_take_turns()
    {
        Skip.Unless(GitRepo.Available, "git isn't on this machine.");
        using var folder = new TemporaryFolder();
        using var beside = new TemporaryFolder();
        Pipelines(folder.Path);
        GitRepo.Init(folder.Path);
        var other = Path.Combine(beside.Path, "other");
        GitRepo.Run(folder.Path, "worktree", "add", "-q", "-b", "other", other);
        using var main = new LibGit2Sharp.Repository(folder.Path);
        using var added = new LibGit2Sharp.Repository(other);

        var first = await RepositoryTurn.WaitAsync(main, CancellationToken.None);
        var second = RepositoryTurn.WaitAsync(added, CancellationToken.None);
        var waited = !second.IsCompleted;
        first.Dispose();
        (await Wait.For(second)).Dispose();

        await Assert.That(waited).IsTrue();
    }

    [Test]
    public async Task Edits_made_at_once_to_pipelines_in_one_repository_are_all_on_pending()
    {
        Skip.Unless(GitRepo.Available, "git isn't on this machine.");
        await using var lab = await DaemonLab.StartAsync();
        var files = Pipelines(lab.Home);
        GitRepo.Init(lab.Home);
        foreach (var file in files)
            await lab.Client.StartAsync(file);

        var edits = Task.WhenAll(files.Select((file, i) => Task.Run(
            () => lab.Client.EditAsync(Path.GetFileNameWithoutExtension(file), new EditRequest([new EditItem("Interval", "set", null, $"{i + 2}h")])))));
        await Wait.For(edits, s_forAll);
        var results = await edits;

        await Assert.That(results.Select(r => r.NotSaved)).IsEquivalentTo(new string?[Files]);
        await Assert.That(CommitsOn(lab.Home)).IsEquivalentTo(results.Select(r => r.Saved!.Sha));
        await Assert.That(TextsOn(lab.Home)).IsEqualTo(TextsCommitted);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_commit_is_made_again_on_top_of_one_git_makes_while_its_being_signed(bool pendingExists)
    {
        Skip.Unless(HeldSigning.Available, "git or mkfifo isn't on this machine.");
        using var folder = new TemporaryFolder();
        var files = Pipelines(folder.Path);
        GitRepo.Init(folder.Path);
        if (pendingExists)
            GitRepo.Run(folder.Path, "branch", "pending");
        using var signing = HeldSigning.In(folder.Path);

        var commit = PendingBranch.CommitAsync(files[0], "Interval 2h\n", "Meep's");
        await Wait.For(signing.Begun);
        var theirs = CommitWithGit(folder.Path, files[1], "Interval 3h\n");
        signing.LetGo();
        var ours = await Wait.For(commit);

        await Assert.That(CommitsOn(folder.Path)).IsEquivalentTo([ours.Sha, theirs]);
        await Assert.That(GitRepo.Run(folder.Path, "rev-parse", "pending~1").Output).IsEqualTo(theirs);
        await Assert.That(PendingBranch.Read(files[0])).IsEqualTo("Interval 2h\n");
        await Assert.That(PendingBranch.Read(files[1])).IsEqualTo("Interval 3h\n");
        await Assert.That(GitRepo.Run(folder.Path, "log", "-1", "--format=%G?", "pending").Output).IsEqualTo("G");
    }

    [Test]
    public async Task A_commit_starts_pending_again_if_its_deleted_while_its_being_signed()
    {
        Skip.Unless(HeldSigning.Available, "git or mkfifo isn't on this machine.");
        using var folder = new TemporaryFolder();
        var files = Pipelines(folder.Path);
        GitRepo.Init(folder.Path);
        await PendingBranch.CommitAsync(files[0], "Interval 2h\n", "Merged");
        using var signing = HeldSigning.In(folder.Path);

        var commit = PendingBranch.CommitAsync(files[1], "Interval 3h\n", "After it");
        await Wait.For(signing.Begun);
        GitRepo.Run(folder.Path, "merge", "-q", "--ff-only", "pending");
        GitRepo.Run(folder.Path, "branch", "-q", "-d", "pending");
        signing.LetGo();
        var made = await Wait.For(commit);

        await Assert.That(CommitsOn(folder.Path)).IsEquivalentTo([made.Sha]); // on top of main, which now has the first
        await Assert.That(PendingBranch.Read(files[0])).IsEqualTo("Interval 2h\n");
    }

    [Test]
    public async Task A_branch_checked_out_while_a_commit_is_being_signed_isnt_moved()
    {
        Skip.Unless(HeldSigning.Available, "git or mkfifo isn't on this machine.");
        using var folder = new TemporaryFolder();
        var files = Pipelines(folder.Path);
        GitRepo.Init(folder.Path);
        GitRepo.Run(folder.Path, "branch", "pending");
        using var signing = HeldSigning.In(folder.Path);

        var commit = PendingBranch.CommitAsync(files[0], "Interval 2h\n", "Edit");
        await Wait.For(signing.Begun);
        GitRepo.Run(folder.Path, "switch", "-q", "pending");
        signing.LetGo();

        await Assert.That(async () => { await Wait.For(commit); }).Throws<PendingBranchException>().WithMessageContaining("pending is checked out");
        await Assert.That(CommitsOn(folder.Path)).IsEmpty();
        await Assert.That(GitRepo.Run(folder.Path, "status", "--porcelain").Output).IsEqualTo("");
    }

    [Test]
    public async Task A_commit_gives_up_when_the_branch_moves_every_time()
    {
        Skip.Unless(HeldSigning.Available, "git or mkfifo isn't on this machine.");
        using var folder = new TemporaryFolder();
        var files = Pipelines(folder.Path);
        GitRepo.Init(folder.Path);
        string[] theirs = [CommitWithGit(folder.Path, files[1], "Interval 3h\n"), CommitWithGit(folder.Path, files[1], "Interval 4h\n")];
        var signings = new Stack<HeldSigning>([HeldSigning.In(folder.Path)]);

        var commit = PendingBranch.CommitAsync(files[0], "Interval 2h\n", "Edit");
        try
        {
            for (var tries = 0; tries < PendingBranch.MostTries; tries++)
            {
                var signing = signings.Peek();
                await Wait.For(signing.Begun);
                GitRepo.Run(folder.Path, "update-ref", "refs/heads/pending", theirs[tries % 2]); // back and forth
                signings.Push(HeldSigning.In(folder.Path)); // for the next try, which isn't to begin before it's there
                signing.LetGo();
            }
        }
        finally
        {
            foreach (var signing in signings)
                signing.Dispose();
        }

        await Assert.That(async () => { await Wait.For(commit); }).Throws<PendingBranchException>()
            .WithMessageContaining($"pending was moved by something else each of the {PendingBranch.MostTries} times");
        await Assert.That(GitRepo.Run(folder.Path, "rev-parse", "pending").Output).IsEqualTo(theirs[(PendingBranch.MostTries - 1) % 2]);
    }

    [Test]
    public async Task A_commit_waits_for_git_to_let_go_of_the_branch()
    {
        Skip.Unless(HeldSigning.Available, "git or mkfifo isn't on this machine.");
        using var folder = new TemporaryFolder();
        var files = Pipelines(folder.Path);
        GitRepo.Init(folder.Path);
        var gitsLock = Path.Combine(folder.Path, ".git", "refs", "heads", "pending.lock"); // as git makes one while it moves a branch
        File.WriteAllText(gitsLock, "");
        using var first = HeldSigning.In(folder.Path);

        var commit = PendingBranch.CommitAsync(files[0], "Interval 2h\n", "Edit");
        await Wait.For(first.Begun);
        using var second = HeldSigning.In(folder.Path);
        first.LetGo();
        await Wait.For(second.Begun); // so it has found the lock, and is trying again
        File.Delete(gitsLock);
        second.LetGo();
        var made = await Wait.For(commit);

        await Assert.That(CommitsOn(folder.Path)).IsEquivalentTo([made.Sha]);
    }

    [Test]
    public async Task A_lock_that_git_left_behind_is_named()
    {
        Skip.Unless(GitRepo.Available, "git isn't on this machine.");
        using var folder = new TemporaryFolder();
        var files = Pipelines(folder.Path);
        GitRepo.Init(folder.Path);
        File.WriteAllText(Path.Combine(folder.Path, ".git", "refs", "heads", "pending.lock"), "");

        await Assert.That(async () => { await PendingBranch.CommitAsync(files[0], "Interval 2h\n", "Edit"); }).Throws<PendingBranchException>()
            .WithMessageContaining("refs/heads/pending.lock");
        await Assert.That(PendingBranch.Read(files[0])).IsNull();
    }

    [Test]
    public async Task A_commit_cancelled_while_its_signed_or_while_it_waits_isnt_made_and_holds_up_no_other()
    {
        Skip.Unless(HeldSigning.Available, "git or mkfifo isn't on this machine.");
        using var folder = new TemporaryFolder();
        var files = Pipelines(folder.Path);
        GitRepo.Init(folder.Path);
        var key = GitRepo.Run(folder.Path, "config", "user.signingkey").Output;
        using var cancelSigned = new CancellationTokenSource();
        using var cancelWaiting = new CancellationTokenSource();
        using var signing = HeldSigning.In(folder.Path);

        var signed = PendingBranch.CommitAsync(files[0], "Interval 2h\n", "Signed", cancellationToken: cancelSigned.Token);
        await Wait.For(signing.Begun);
        GitRepo.Run(folder.Path, "config", "user.signingkey", key);
        var waiting = PendingBranch.CommitAsync(files[1], "Interval 3h\n", "Waiting", cancellationToken: cancelWaiting.Token);
        var last = PendingBranch.CommitAsync(files[2], "Interval 4h\n", "Last");

        await cancelWaiting.CancelAsync();
        await Assert.That(async () => { await Wait.For(waiting); }).Throws<OperationCanceledException>();
        await Assert.That(last.IsCompleted).IsFalse(); // the first is still being signed
        await cancelSigned.CancelAsync();
        await Assert.That(async () => { await Wait.For(signed); }).Throws<OperationCanceledException>();
        var made = await Wait.For(last);

        await Assert.That(CommitsOn(folder.Path)).IsEquivalentTo([made.Sha]);
    }

    [Test]
    public async Task A_commit_in_one_repository_doesnt_hold_up_another()
    {
        Skip.Unless(HeldSigning.Available, "git or mkfifo isn't on this machine.");
        using var slow = new TemporaryFolder();
        using var quick = new TemporaryFolder();
        var held = Pipelines(slow.Path)[0];
        var file = Pipelines(quick.Path)[0];
        GitRepo.Init(slow.Path);
        GitRepo.Init(quick.Path);
        using var signing = HeldSigning.In(slow.Path);

        var first = PendingBranch.CommitAsync(held, "Interval 2h\n", "Held");
        await Wait.For(signing.Begun);
        var second = await Wait.For(PendingBranch.CommitAsync(file, "Interval 2h\n", "Not held"));
        var heldStill = !first.IsCompleted;
        signing.LetGo();
        await Wait.For(first);

        await Assert.That(heldStill).IsTrue();
        await Assert.That(CommitsOn(quick.Path)).IsEquivalentTo([second.Sha]);
    }

    // Pipeline files in a folder, each of which a test commits a text of its own for.
    private static string[] Pipelines(string folder) =>
        [.. Enumerable.Range(0, Files).Select(i =>
        {
            var file = Path.Combine(folder, $"pipeline{i}.meep");
            File.WriteAllText(file, "Interval 1h\n");
            return file;
        })];

    private static async Task<PendingCommit[]> AllAtOnce(string[] files)
    {
        var commits = Task.WhenAll(files.Select((file, i) => Task.Run(() => PendingBranch.CommitAsync(file, $"Interval {i + 2}h\n", $"Edit {i}"))));
        await Wait.For(commits, s_forAll);
        return await commits;
    }

    // What AllAtOnce commits, and how pending has it.
    private static string TextsCommitted { get; } = string.Join(", ", Enumerable.Range(0, Files).Select(i => $"Interval {i + 2}h"));

    private static string TextsOn(string folder) =>
        string.Join(", ", Enumerable.Range(0, Files).Select(i => GitRepo.Run(folder, "show", $"pending:pipeline{i}.meep").Output));

    private static string[] CommitsOn(string folder) =>
        GitRepo.Run(folder, "log", "--format=%H", "main..pending") is (0, var output) ? output.Split('\n', StringSplitOptions.RemoveEmptyEntries) : [];

    // Commits a file to pending with git, as its user might from a working tree of its own, and returns the commit's SHA.
    private static string CommitWithGit(string folder, string file, string text)
    {
        using var beside = new TemporaryFolder();
        var tree = Path.Combine(beside.Path, "theirs");
        var start = GitRepo.Run(folder, "rev-parse", "--verify", "-q", "pending").Code == 0 ? "pending" : "main";
        GitRepo.Run(folder, "worktree", "add", "-q", "--detach", tree, start);
        File.WriteAllText(Path.Combine(tree, Path.GetFileName(file)), text);
        GitRepo.Run(tree, "commit", "-q", "-a", "-m", "Theirs");
        var commit = GitRepo.Run(tree, "rev-parse", "HEAD").Output;
        GitRepo.Run(folder, "update-ref", "refs/heads/pending", commit);
        GitRepo.Run(folder, "worktree", "remove", "--force", tree);
        return commit;
    }
}
