using System.Diagnostics;

namespace Meep2.Tests.Support;

/// <summary>
/// Stops the processes a test leaves running in the background, found by a word on their command lines such as the
/// name of the test's <see cref="TemporaryFolder"/>. Disposing stops them; if the test process dies first, as when a
/// test run is stopped part-way, a watchdog stops them as soon as it's gone. For macOS and Linux.
/// </summary>
/// <remarks>
/// The background process of <c>meep run --detach</c> leaves the test's session, so nothing that stops the test run
/// reaches it. The watchdog does the same: it's in a process group of its own and not a child of the test process, so
/// killing the test's process group or process tree, or Ctrl+C in its terminal, leaves it to do its work.
/// </remarks>
public sealed class DetachedProcesses : IDisposable
{
    private readonly string _marker;
    private readonly int _watchdog;

    /// <param name="marker">
    /// A word on the command line of every process to stop, and of no other, such as a temporary folder's name. It's
    /// matched as a pattern by <c>pkill -f</c>, so letters, digits and hyphens only.
    /// </param>
    public DetachedProcesses(string marker)
    {
        if (marker.Length == 0 || !marker.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
            throw new ArgumentException("The marker is matched as a pattern, so letters, digits and hyphens only.", nameof(marker));
        _marker = marker;
        // set -m gives the background job a process group of its own, and the outer shell exits at once, so the
        // watchdog is nobody's child. The marker goes in the environment, not the command line, so pkill passes over
        // the watchdog.
        var start = new ProcessStartInfo("sh",
        [
            "-c",
            """set -m; ( trap "" INT HUP TERM; while kill -0 "$OWNER" 2>/dev/null; do sleep 0.5; done; pkill -TERM -f "$MARKER" ) >/dev/null 2>&1 </dev/null & echo $!""",
        ])
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        start.Environment["OWNER"] = Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        start.Environment["MARKER"] = marker;
        using var shell = Process.Start(start)!;
        var said = shell.StandardOutput.ReadToEnd();
        shell.WaitForExit();
        _watchdog = int.Parse(said.Trim(), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Whether any of the processes is running.</summary>
    public bool Any() => Run("pgrep", "-f", _marker) == 0;

    /// <summary>Stops the watchdog, then the processes: politely, then by force if they're still there after a while.</summary>
    public void Dispose()
    {
        Run("kill", "-KILL", _watchdog.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (!Any())
            return;
        Run("pkill", "-TERM", "-f", _marker);
        var deadline = DateTime.UtcNow + Wait.Limit;
        while (Any() && DateTime.UtcNow < deadline)
            Thread.Sleep(50);
        Run("pkill", "-KILL", "-f", _marker);
    }

    private static int Run(string program, params string[] arguments)
    {
        var start = new ProcessStartInfo(program, arguments) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        using var process = Process.Start(start)!;
        process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode;
    }
}
