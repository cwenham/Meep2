using System.Runtime.InteropServices;
using LibGit2Sharp;

namespace Meep2.Git;

/// <summary>
/// What Meep needs of libgit2 that LibGit2Sharp doesn't offer: moving a branch only if it's still where it was found. It
/// calls the native library that LibGit2Sharp's package carries.
/// </summary>
/// <remarks>
/// LibGit2Sharp's own <c>Refs.UpdateTarget</c> reads the branch again and moves it from wherever it is by then, so a
/// commit something else put there since would be lost from the branch.
/// </remarks>
internal static class LibGit2
{
    private const string Library = "git2";

    private const int NotFound = -3, Locked = -14, Modified = -15; // GIT_ENOTFOUND, GIT_ELOCKED, GIT_EMODIFIED

    // The library's file is named for the commit of libgit2 it was built from, which changes with LibGit2Sharp's version.
    static LibGit2() => NativeLibrary.SetDllImportResolver(typeof(LibGit2).Assembly, (name, _, search) =>
        name == Library ? NativeLibrary.Load($"git2-{GlobalSettings.Version.LibGit2CommitSha}", typeof(Repository).Assembly, search) : 0);

    // What libgit2 takes for a branch that isn't there.
    private static readonly byte[] s_nowhere = new byte[20];

    /// <summary>
    /// Moves a branch from one commit to another, or makes it. Git's own lock is held from looking at where it is to moving
    /// it, so nothing else can move it in between.
    /// </summary>
    /// <param name="repository">The repository it's in.</param>
    /// <param name="reference">The branch's full name, such as <c>refs/heads/pending</c>.</param>
    /// <param name="from">The commit it has to be at, or null if it mustn't be there yet.</param>
    /// <param name="to">The commit to move it to.</param>
    /// <param name="message">What to say in its reflog.</param>
    /// <returns>Whether it was moved. If not, it's at another commit, or gone, or something else has made it.</returns>
    /// <exception cref="LockedFileException">Something else is moving it at this moment.</exception>
    /// <exception cref="LibGit2SharpException">Git couldn't move it.</exception>
    public static bool TryMove(Repository repository, string reference, ObjectId? from, ObjectId to, string message)
    {
        ThrowIfFailed(git_repository_open(out var opened, repository.Info.Path));
        try
        {
            var result = git_reference_create_matching(out var moved, opened, reference, to.RawId, force: 1, from?.RawId ?? s_nowhere, message);
            if (result is Modified or NotFound)
                return false;
            ThrowIfFailed(result);
            git_reference_free(moved);
            return true;
        }
        finally
        {
            git_repository_free(opened);
        }
    }

    private static void ThrowIfFailed(int result)
    {
        if (result >= 0)
            return;
        var error = git_error_last(); // starts with a pointer to its message
        var message = (error == 0 ? null : Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(error))) ?? $"libgit2 returned {result}";
        throw result == Locked ? new LockedFileException(message) : new LibGit2SharpException(message);
    }

    [DllImport(Library)]
    private static extern int git_repository_open(out nint repository, [MarshalAs(UnmanagedType.LPUTF8Str)] string path);

    [DllImport(Library)]
    private static extern void git_repository_free(nint repository);

    [DllImport(Library)]
    private static extern int git_reference_create_matching(
        out nint reference,
        nint repository,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        byte[] id,
        int force,
        byte[] currentId,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string logMessage);

    [DllImport(Library)]
    private static extern void git_reference_free(nint reference);

    [DllImport(Library)]
    private static extern nint git_error_last();
}
