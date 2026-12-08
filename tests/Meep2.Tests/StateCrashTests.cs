using System.Diagnostics;
using System.Globalization;
using Meep2.Codec.State;
using Meep2.Tests.Support;

namespace Meep2.Tests;

/// <summary>
/// The state store when its process is killed (state-store.md, "How it's tested"): <c>meep run --state</c> is killed
/// with SIGKILL at random moments, mid-write and mid-snapshot, and its folder must open whole each time, with its
/// counts never going back.
/// </summary>
public class StateCrashTests
{
    // Ticks fast, writes every 10ms, and snapshots whenever the log passes 2 KB, so kills land in both.
    private const string Ticker = """
        defaults
            state-flush = 10ms
            state-snapshot = 2KB

        Interval 5ms missed=skip
            Enumerate "Countries"
                WriteLine "{msg.Index}"
        """;

    [Test]
    public async Task A_killed_run_leaves_a_folder_that_opens_whole_and_never_goes_back()
    {
        if (OperatingSystem.IsWindows())
            return;
        using var home = new TemporaryFolder();
        var file = home.Write("ticker.meep", Ticker);
        var folder = StateFolder.For(home.Path, "ticker");
        var random = new Random(4);
        long lastTicks = 0, lastPlace = 0;
        var snapshots = new HashSet<int>();
        for (var run = 0; run < 12; run++)
        {
            var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "meep"), ["run", "--state", file])
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            start.Environment["MEEP_HOME"] = home.Path;
            using var process = Process.Start(start)!;
            _ = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();

            // Once this run has the folder and is writing, let it run a while, then kill it without warning.
            var started = DateTime.UtcNow;
            await Wait.Until(() => Owner(folder) == process.Id && Directory.GetFiles(folder, "*.log").Any(f => File.GetLastWriteTimeUtc(f) > started));
            await Task.Delay(random.Next(20, 400));
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();

            using var opened = StateFolder.Open(folder, new StateFolderOptions { Sync = false });
            var damage = opened.Saved.Notices.Where(n => n.Contains("damaged", StringComparison.Ordinal)).ToList();
            await Assert.That(damage).IsEmpty();
            snapshots.Add(opened.Generation);
            var ticks = Number(opened.Saved, "Interval", 0);
            var place = Number(opened.Saved, "Enumerate", -1);
            await Assert.That(ticks).IsGreaterThanOrEqualTo(lastTicks);
            await Assert.That(place).IsGreaterThanOrEqualTo(lastPlace);
            lastTicks = ticks;
            lastPlace = place;
        }
        await Assert.That(lastTicks).IsGreaterThan(0);
        await Assert.That(snapshots.Count).IsGreaterThan(1); // it snapshotted between kills
    }

    // The process that has the folder, as its owner file says.
    private static int? Owner(string folder)
    {
        try
        {
            return int.TryParse(File.ReadAllText(Path.Combine(folder, "owner")).Trim(), CultureInfo.InvariantCulture, out var pid) ? pid : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    // A container's number: Interval's count (the first of its fields) or Enumerate's place.
    private static long Number(SavedState saved, string verb, int field)
    {
        var container = saved.Containers.Where(c => c.Key.Verb == verb).Select(c => c.Value).SingleOrDefault();
        if (container is null || !container.DescribeJson(Meep2.Daemon.MessageJson.Write).Any())
            return 0;
        var value = container.DescribeJson(Meep2.Daemon.MessageJson.Write).Single().Value;
        return field < 0 ? value.GetInt64() : value[field].GetInt64();
    }
}
