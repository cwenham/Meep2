using System.Runtime.InteropServices;

namespace Meep2.Daemon;

/// <summary>A user of this machine, as its accounts database has them.</summary>
/// <param name="Name">The user's name, such as <c>meep</c>.</param>
/// <param name="Id">The user's ID.</param>
/// <param name="Group">The ID of the user's primary group.</param>
/// <param name="Home">The user's home folder.</param>
public sealed record SystemUser(string Name, uint Id, uint Group, string Home)
{
    /// <summary>Meep's folder for this user, unless <c>MEEP_HOME</c> says otherwise: <c>.meep</c> in their home.</summary>
    public string MeepHome => Path.Combine(Home, ".meep");
}

/// <summary>
/// Users and groups of this machine, and changing who owns a file, for running the daemon as a service under a user of
/// its own and sharing its socket with a group (<c>meep daemon install --system --user</c>, <c>socket-group</c>). macOS
/// and Linux only.
/// </summary>
public static class SystemAccounts
{
    /// <summary>Whether this process runs as root.</summary>
    public static bool IsRoot => !OperatingSystem.IsWindows() && GetEffectiveUserId() == 0;

    /// <summary>The user called <paramref name="name"/>, or null if there's none.</summary>
    public static SystemUser? User(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (OperatingSystem.IsWindows())
            return null;
        var entry = GetPasswordEntry(name);
        if (entry == IntPtr.Zero)
            return null;
        // struct passwd starts { char *pw_name; char *pw_passwd; uid_t pw_uid; gid_t pw_gid; } on both systems. pw_dir
        // comes after pw_change, pw_class and pw_gecos on macOS and the BSDs, and after pw_gecos alone on Linux.
        var id = (uint)Marshal.ReadInt32(entry, 2 * IntPtr.Size);
        var group = (uint)Marshal.ReadInt32(entry, 2 * IntPtr.Size + 4);
        var home = Marshal.ReadIntPtr(entry, OperatingSystem.IsLinux() ? 4 * IntPtr.Size : 6 * IntPtr.Size);
        return new SystemUser(name, id, group, Marshal.PtrToStringUTF8(home) ?? "/");
    }

    /// <summary>The ID of the group called <paramref name="name"/>, or null if there's none.</summary>
    public static uint? Group(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (OperatingSystem.IsWindows())
            return null;
        // struct group { char *gr_name; char *gr_passwd; gid_t gr_gid; char **gr_mem; }
        var entry = GetGroupEntry(name);
        return entry == IntPtr.Zero ? null : (uint)Marshal.ReadInt32(entry, 2 * IntPtr.Size);
    }

    /// <summary>Gives a file or folder to a user and group. Pass <see cref="Unchanged"/> to leave either as it is.</summary>
    /// <exception cref="UnauthorizedAccessException">This process may not: only root may give a file away, and others may only give it to a group they're in.</exception>
    public static void ChangeOwner(string path, uint user, uint group)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (ChangeOwnerOf(path, user, group) != 0)
            throw new UnauthorizedAccessException($"Couldn't change who owns {path}: {Marshal.GetLastPInvokeErrorMessage()}.");
    }

    /// <summary>Leaves the user or group as it is, in <see cref="ChangeOwner"/>.</summary>
    public const uint Unchanged = uint.MaxValue;

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint GetEffectiveUserId();

    [DllImport("libc", EntryPoint = "getpwnam", CharSet = CharSet.Ansi, BestFitMapping = false)]
    private static extern IntPtr GetPasswordEntry(string name);

    [DllImport("libc", EntryPoint = "getgrnam", CharSet = CharSet.Ansi, BestFitMapping = false)]
    private static extern IntPtr GetGroupEntry(string name);

    [DllImport("libc", EntryPoint = "chown", CharSet = CharSet.Ansi, BestFitMapping = false, SetLastError = true)]
    private static extern int ChangeOwnerOf(string path, uint user, uint group);
}
