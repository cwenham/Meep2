using LibGit2Sharp;

namespace Meep2.Git;

/// <summary>A text a pipeline has run, and the commit it was read at or that has it, if one does.</summary>
internal sealed class KnownText(Commit? commit, Func<string> text)
{
    private readonly Lazy<string> _text = new(text);

    public Commit? Commit => commit;

    public string Text => _text.Value;
}

/// <summary>
/// The texts a pipeline has run, in its file's repository, which tell the changes to the file that the pipeline has from
/// those it doesn't. They're what an edit's commit is placed by, so that it undoes nobody's work (Q1021).
/// </summary>
/// <param name="repository">The file's repository.</param>
/// <param name="path">The file's path in it.</param>
/// <param name="known">The texts, oldest first: the one in the commit the file was read at, if there was one, the one read, and those committed since.</param>
internal sealed class KnownTexts(Repository repository, string path, IReadOnlyList<KnownText> known)
{
    private KnownText Loaded => known[0];

    /// <summary>A file's text in a commit, or null if the commit has no such file.</summary>
    public static string? TextIn(Commit commit, string path) => commit[path]?.Target is Blob blob ? blob.GetContentText() : null;

    /// <summary>
    /// Where the commit of an edit goes. On a branch with changes of its own, that's on top of them, merged with any to
    /// the file that the pipeline doesn't have. A new branch, or one that has been merged, starts from the commit that's
    /// checked out. But if the file has been changed there since the pipeline was loaded, it starts from the commit the
    /// pipeline was loaded at, beside the change, and Git merges the two when the branch is merged.
    /// </summary>
    /// <param name="tip">The branch.</param>
    /// <param name="text">The pipeline's text, with the edit made.</param>
    /// <exception cref="PendingBranchException">The edit can't be merged with the other changes.</exception>
    public EditPlace Place(BranchTip tip, string text)
    {
        var onBranch = tip.Existing is null ? null : NewestIn(tip.Parent);
        if (onBranch is null && repository.Head.Tip is { } head)
        {
            var since = NewestIn(head);
            // Beside a commit that doesn't have the file, Git would find it added twice, and couldn't merge the two.
            var start = since?.Commit is { } before && before[path] is not null && !IsAsIn(head, since) ? before : head;
            if (tip.Existing is null || PendingBranch.Contains(repository, start, tip.Parent))
                return StartedAt(start, head, since ?? Loaded, tip.Name, text);
        }
        return Merged(tip.Parent, onBranch ?? Loaded, text, tip.Name)
            ?? throw CantMerge(tip.Name, "To commit it apart from them, make it again and name another branch.");
    }

    // A branch's first commit, on the one that's checked out or beside it.
    private EditPlace StartedAt(Commit start, Commit head, KnownText since, string branch, string text)
    {
        var checkedOut = repository.Info.IsHeadDetached ? "The commit that's checked out" : repository.Head.FriendlyName;
        var place = Merged(start, since, text, checkedOut)
            ?? throw CantMerge(checkedOut, "To keep both, make the edit in the file as well, then reload the pipeline.");
        return start.Id == head.Id ? place : place with
        {
            OtherChanges = $"{path} has been changed in a commit since the running pipeline was loaded from it, so this commit is beside that one. Merging {branch} merges the two.",
        };
    }

    // The newest of the texts whose commit is in another's history, or null if none is.
    private KnownText? NewestIn(Commit commit)
    {
        if (known[^1].Commit?.Id == commit.Id)
            return known[^1];
        // Those committed since the pipeline was loaded can only be among the commits since then.
        var since = repository.Commits.QueryBy(Loaded.Commit is { } loaded
            ? new CommitFilter { IncludeReachableFrom = commit, ExcludeReachableFrom = loaded }
            : new CommitFilter { IncludeReachableFrom = commit }).Select(c => c.Id).ToHashSet();
        return known.LastOrDefault(k => k.Commit is { } made && since.Contains(made.Id))
            ?? (Loaded.Commit is { } from && PendingBranch.Contains(repository, commit, from) ? Loaded : null);
    }

    // Whether a commit has the file as an earlier one of the pipeline's has it, or has a text the pipeline has run since,
    // as it does once an edit's branch has been squashed into it.
    private bool IsAsIn(Commit commit, KnownText since) =>
        commit[path]?.Target.Id == since.Commit![path]?.Target.Id || HasRun(TextIn(commit, path), since);

    private bool HasRun(string? text, KnownText since) => known.SkipWhile(k => k != since).Any(k => k.Text == text);

    // The pipeline's text on top of a commit, merged with what the file has there that the pipeline doesn't, or null if
    // they can't be merged. A file that isn't there has nothing to lose, so it's written again.
    private EditPlace? Merged(Commit parent, KnownText since, string text, string where)
    {
        var there = TextIn(parent, path);
        if (there is null || there == text || HasRun(there, since))
            return new EditPlace(parent, text);
        return LibGit2.Merge(since.Text, there, text) is { } merged
            ? new EditPlace(parent, merged, $"{where} has changes to {path} that the running pipeline doesn't, and the edit was merged with them.")
            : null;
    }

    private PendingBranchException CantMerge(string where, string toKeepBoth) => new(
        $"{where} has changes to {path} that the running pipeline doesn't, on the same lines as its edits or next to them, so Git can't merge the two. The edit is only in the running pipeline. {toKeepBoth}");
}
