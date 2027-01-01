using LibGit2Sharp;

namespace Meep2.Git;

/// <summary>
/// The branch write-back commits to, and the commit it goes on top of: the branch's tip if it exists, and otherwise
/// the commit that's checked out, which starts it.
/// </summary>
internal sealed record BranchTip(string Name, Branch? Existing, Commit Parent)
{
    /// <summary>The branch, checked as one write-back may commit to.</summary>
    /// <exception cref="PendingBranchException">Git doesn't allow the name, the branch is checked out, or the repository has no commits to start from.</exception>
    public static BranchTip Find(Repository repository, string branch)
    {
        if (!Reference.IsValidName(HeadsFolder + branch))
            throw new PendingBranchException($"{branch} isn't a name Git allows for a branch.");
        if (!repository.Info.IsHeadDetached && repository.Head.FriendlyName == branch)
        {
            throw new PendingBranchException(
                $"{branch} is checked out in {repository.Info.WorkingDirectory}, so committing to it would leave your working tree behind. Check out another branch, or name another for the edit.");
        }
        var existing = repository.Branches[branch];
        var parent = existing?.Tip ?? repository.Head.Tip
            ?? throw new PendingBranchException($"The repository at {repository.Info.WorkingDirectory} has no commits yet, so there's nothing for {branch} to start from.");
        return new BranchTip(branch, existing, parent);
    }

    /// <summary>
    /// Moves the branch to a new commit built on this tip, or makes it there. If the branch has been moved, made or
    /// deleted since it was found, as by a <c>git</c> command, it's left alone: moving it would lose what's on it.
    /// </summary>
    /// <returns>Whether it was moved. If not, find the tip again, and build on that.</returns>
    /// <exception cref="PendingBranchException">The branch has been checked out since.</exception>
    /// <exception cref="LockedFileException">Something else is moving it at this moment.</exception>
    public bool TryMoveTo(Repository repository, ObjectId commit, string message)
    {
        Find(repository, Name); // again, in case it has been checked out
        return LibGit2.TryMove(repository, HeadsFolder + Name, Existing is null ? null : Parent.Id, commit, $"meep: {message.Split('\n')[0]}");
    }

    private const string HeadsFolder = "refs/heads/";
}
