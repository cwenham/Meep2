namespace Meep2.Daemon;

/// <summary>
/// Shares the daemon's socket with a group (<c>socket-group</c>), so other users in it can connect: the socket becomes
/// readable and writable by the group (660), and the folders down to it passable by the group (710), so it can reach
/// the socket by name but not list or open anything else there. Connecting isn't being let in: anyone but the daemon's
/// own user still needs a credential, as over TLS.
/// </summary>
public static class SocketSharing
{
    /// <summary>The group's ID, checked before the daemon starts listening.</summary>
    /// <exception cref="DaemonException">There's no such group, or this system can't share a socket.</exception>
    public static uint GroupOf(string group)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(group);
        if (OperatingSystem.IsWindows())
            throw new DaemonException(0, "socket-group is for macOS and Linux. On Windows, the socket's folder in your profile keeps other users out.");
        return SystemAccounts.Group(group)
            ?? throw new DaemonException(0, $"socket-group names {group}, but there's no group called {group} on this machine.");
    }

    /// <summary>
    /// Shares <paramref name="socket"/> with the group, and the folders from <paramref name="home"/> down to it, or the
    /// socket's own folder if it isn't in <paramref name="home"/>.
    /// </summary>
    /// <exception cref="DaemonException">The daemon's user isn't in the group, so it can't give the socket to it.</exception>
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public static void Share(string socket, string home, string group, uint groupId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(socket);
        ArgumentException.ThrowIfNullOrWhiteSpace(home);
        try
        {
            foreach (var folder in FoldersTo(Path.GetFullPath(socket), Path.GetFullPath(home)))
            {
                SystemAccounts.ChangeOwner(folder, SystemAccounts.Unchanged, groupId);
                File.SetUnixFileMode(folder, Meep2.Shared.PrivateFolders.Passable);
            }
            SystemAccounts.ChangeOwner(socket, SystemAccounts.Unchanged, groupId);
            File.SetUnixFileMode(socket, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite);
        }
        catch (UnauthorizedAccessException exception)
        {
            throw new DaemonException(0, $"socket-group names {group}, but the daemon couldn't share its socket with it: {exception.Message} The daemon's user must be in {group}.", innerException: exception);
        }
    }

    // From Meep's folder down to the socket's, or the socket's alone.
    private static IEnumerable<string> FoldersTo(string socket, string home)
    {
        var folder = Path.GetDirectoryName(socket)!;
        var relative = Path.GetRelativePath(home, folder);
        if (relative == ".")
            return [home];
        if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
            return [folder];
        var folders = new List<string> { home };
        var at = home;
        foreach (var part in relative.Split(Path.DirectorySeparatorChar))
            folders.Add(at = Path.Combine(at, part));
        return folders;
    }
}
