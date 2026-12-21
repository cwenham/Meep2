using Meep2.Daemon;
using Meep2.Tests.Support;

namespace Meep2.Tests;

/// <summary>The daemon's log: each line's time, and why the daemon stopped (Q784–Q786).</summary>
public class DaemonLogTests
{
    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now.ToUniversalTime();

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.CreateCustomTimeZone("test", now.Offset, "test", "test");
    }

    [Test]
    public async Task Each_line_starts_with_its_time_however_it_was_written()
    {
        var inner = new StringWriter { NewLine = "\n" };
        var log = new TimestampedWriter(inner, new FixedClock(new DateTimeOffset(2026, 12, 20, 19, 17, 9, 123, TimeSpan.FromHours(-5)))) { NewLine = "\n" };

        log.WriteLine("meep daemon is listening");
        log.WriteLine("two\nlines");
        log.Write("in ");
        log.Write("parts\n");
        log.Write("unfinished");
        await Assert.That(inner.ToString()).DoesNotContain("unfinished"); // kept until its line ends, or a flush
        log.Flush();

        await Assert.That(inner.ToString()).IsEqualTo("""
            2026-12-20 19:17:09.123 -05:00 meep daemon is listening
            2026-12-20 19:17:09.123 -05:00 two
            2026-12-20 19:17:09.123 -05:00 lines
            2026-12-20 19:17:09.123 -05:00 in parts
            2026-12-20 19:17:09.123 -05:00 unfinished
            """.Replace("\r\n", "\n"));
    }

    [Test]
    public async Task A_stop_over_the_socket_says_who_asked_and_from_which_process()
    {
        await using var lab = await DaemonLab.StartAsync();

        await lab.Client.StopDaemonAsync();
        await Wait.For(lab.Daemon.StopRequested);

        var asked = $"meep daemon is stopping, because it was asked by {Environment.UserName}, the daemon's own user, over the local socket";
        await Assert.That(lab.Log.ToString()).Contains(asked);
        if (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())
            await Assert.That(lab.Log.ToString()).Contains($"{asked}, from process {Environment.ProcessId} (");
        await Assert.That(lab.Log.ToString()).Contains("meep daemon has stopped");
    }

    [Test]
    public async Task A_cancelled_daemon_says_why_it_was_cancelled()
    {
        await using var lab = DaemonLab.Create();
        using var stop = new CancellationTokenSource();
        var running = lab.Daemon.RunAsync(stop.Token, () => "it was sent SIGTERM");
        await DaemonLab.UntilAnswering(lab.Options.Socket, running);

        await stop.CancelAsync();
        await Wait.For(running);

        var log = lab.Log.ToString();
        await Assert.That(log).Contains("meep daemon is stopping, because it was sent SIGTERM");
        await Assert.That(log.IndexOf("meep daemon is stopping", StringComparison.Ordinal)).IsEqualTo(log.LastIndexOf("meep daemon is stopping", StringComparison.Ordinal));
    }

    [Test]
    public async Task Stopping_twice_waits_for_the_first_stop_and_logs_its_reason_only()
    {
        await using var lab = await DaemonLab.StartAsync();

        var first = lab.Daemon.StopAsync("the first asked");
        var second = lab.Daemon.StopAsync("the second asked");
        await Wait.For(second);

        await Assert.That(first.IsCompleted).IsTrue();
        await Assert.That(lab.Log.ToString()).Contains("because the first asked");
        await Assert.That(lab.Log.ToString()).DoesNotContain("the second asked");
    }
}
