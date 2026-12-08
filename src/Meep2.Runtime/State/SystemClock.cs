using System.Runtime.InteropServices;

namespace Meep2.Runtime;

/// <summary>Whether the computer's clock can be believed (Q419).</summary>
public static class SystemClock
{
    // adjtimex's answer when the kernel's clock isn't synchronised.
    private const int TimeError = 5;

    /// <summary>
    /// Whether the computer's clock is synchronised: on Linux, as the kernel's <c>adjtimex</c> says, which NTP clients
    /// such as <c>systemd-timesyncd</c> and <c>chrony</c> keep up to date; elsewhere, always, as macOS and Windows keep
    /// their clocks from the start.
    /// </summary>
    public static bool IsSynchronised()
    {
        if (!OperatingSystem.IsLinux())
            return true;
        try
        {
            // struct timex is about 208 bytes; zeroed, with modes 0, adjtimex only reads.
            var timex = new byte[512];
            return Adjtimex(timex) is var state && state >= 0 && state != TimeError;
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            return true;
        }
    }

    [DllImport("libc", EntryPoint = "adjtimex", SetLastError = true)]
    private static extern int Adjtimex(byte[] timex);
}
