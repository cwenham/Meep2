using System.Collections.Concurrent;
using LibGit2Sharp;
using Meep2.Shared;

namespace Meep2.Git;

/// <summary>
/// A turn at committing to a repository: one at a time for each repository within this process, so that a commit is built
/// on the one before it. Dispose it to let the next one go.
/// </summary>
/// <remarks>
/// Another process, such as your own <c>git</c>, doesn't wait for it, so a branch can still move during a turn
/// (<see cref="BranchTip.TryMoveTo"/>).
/// </remarks>
internal sealed class RepositoryTurn : IDisposable
{
    // One for each repository committed to, kept for as long as the process runs, since there are only ever a few.
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> s_repositories = new(StringComparer.Ordinal);

    private readonly SemaphoreSlim _repository;

    private RepositoryTurn(SemaphoreSlim repository) => _repository = repository;

    /// <summary>Waits for the repository's turns before this one to finish.</summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled, so there's no turn to let go of.</exception>
    public static async Task<RepositoryTurn> WaitAsync(Repository repository, CancellationToken cancellationToken)
    {
        var turns = s_repositories.GetOrAdd(RealPaths.Comparable(BranchesFolderOf(repository)), _ => new SemaphoreSlim(1, 1));
        await turns.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new RepositoryTurn(turns);
    }

    /// <summary>Lets the next one go.</summary>
    public void Dispose() => _repository.Release();

    // The .git folder that holds the branches. A working tree added with git worktree has a folder of its own inside it,
    // where a file says how to get to the one they share.
    private static string BranchesFolderOf(Repository repository)
    {
        var own = repository.Info.Path;
        var shared = Path.Combine(own, "commondir");
        return RealPaths.Of(File.Exists(shared) ? Path.Combine(own, File.ReadAllText(shared).Trim()) : own).TrimEnd('/', '\\');
    }
}
