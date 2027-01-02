using LibGit2Sharp;

namespace Meep2.Git;

/// <summary>
/// Where the text a pipeline runs came from in its file's repository: the commit that was checked out when the file was
/// read, and the commits write-back has made of the text since. Changes to the file in any other commit are ones the
/// pipeline doesn't have, and an edit's commit keeps them (Q1021). It isn't safe to use from two threads at once.
/// </summary>
/// <param name="checkedOut">The commit that was checked out just before the file was read, from <see cref="CheckedOut"/>, or null if there was none.</param>
/// <param name="read">The file's text as it was read.</param>
public sealed class TextHistory(string? checkedOut, string read)
{
    // Oldest first, each with the text the pipeline ran, or null if that's what the commit has for the file, as it is
    // unless it was merged with other changes.
    private readonly List<(string Sha, string? Ran)> _commits = [];

    /// <summary>
    /// The commit that's checked out in a file's repository, or null if there's none, or the file isn't in one. Ask just
    /// before reading the file: asked afterwards, it could be a newer commit, with changes the text read doesn't have.
    /// </summary>
    public static string? CheckedOut(string file)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (PendingBranch.RootAbove(Path.GetFullPath(file)) is null)
            return null; // found without Git's library, which a daemon whose pipelines aren't in repositories never loads
        try
        {
            using var repository = PendingBranch.Open(file, out _);
            return repository.Head.Tip?.Sha;
        }
        catch (Exception exception) when (exception is PendingBranchException or LibGit2SharpException)
        {
            return null; // it's no reason not to load a pipeline, and an edit to it says why
        }
    }

    /// <summary>Records a commit write-back made.</summary>
    /// <param name="commit">The commit.</param>
    /// <param name="ran">The pipeline's text.</param>
    /// <param name="committed">The file's text in the commit, which has other changes too if it was merged with them.</param>
    internal void Add(ObjectId commit, string ran, string committed) => _commits.Add((commit.Sha, ran == committed ? null : ran));

    /// <summary>The texts the pipeline has run, oldest first, for finding where an edit's commit goes in the repository.</summary>
    /// <param name="repository">The file's repository.</param>
    /// <param name="path">The file's path in the repository.</param>
    internal KnownTexts In(Repository repository, string path)
    {
        List<KnownText> known = [new(null, () => read)];
        // The file may have had changes that weren't committed when it was read, so the commit's text is known as well.
        if (Commit(checkedOut) is { } from)
            known.Insert(0, new KnownText(from, () => KnownTexts.TextIn(from, path) ?? read));
        foreach (var (sha, ran) in _commits)
        {
            if (Commit(sha) is { } made)
                known.Add(new KnownText(made, () => ran ?? KnownTexts.TextIn(made, path) ?? read));
        }
        return new KnownTexts(repository, path, known);

        // Null too if it has gone, as one that no branch has does in time.
        Commit? Commit(string? sha) => sha is null ? null : repository.Lookup<Commit>(sha);
    }
}
