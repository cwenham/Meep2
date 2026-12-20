namespace Meep2.Cli;

/// <summary>
/// Why this process was asked to stop, by Ctrl+C or a signal (Q785), so a command that keeps a log, as
/// <c>meep daemon</c> does, can say why in it; otherwise it's said on standard error, as it happens.
/// </summary>
internal static class StopSignal
{
    private static string? _reason;
    private static int _logged;

    /// <summary>Why the process was asked to stop, or null if it hasn't been.</summary>
    public static string? Reason => Volatile.Read(ref _reason);

    /// <summary>
    /// Says that a command logs why it stopped itself, until the result is disposed, so the stop isn't also announced
    /// on standard error.
    /// </summary>
    public static IDisposable LoggedElsewhere()
    {
        Interlocked.Increment(ref _logged);
        return new Release();
    }

    /// <summary>
    /// Records <paramref name="reason"/>, if no other was first, and writes <paramref name="announcement"/> to standard
    /// error unless a command logs it, or <paramref name="always"/>, as for a hint on what to do next.
    /// </summary>
    public static void Raise(string reason, string announcement, bool always = false)
    {
        Interlocked.CompareExchange(ref _reason, reason, null);
        if (always || Volatile.Read(ref _logged) == 0)
            Console.Error.WriteLine(announcement);
    }

    private sealed class Release : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0)
                Interlocked.Decrement(ref _logged);
        }
    }
}
