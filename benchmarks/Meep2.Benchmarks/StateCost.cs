using System.Diagnostics;
using Meep2.Codec;
using Meep2.Codec.State;
using Meep2.Modules;
using Meep2.SDK.Messages;
using Meep2.SDK.State;

namespace Meep2.Benchmarks;

/// <summary>
/// What the state store costs on its own (state-store.md): writing frames, synced and not, and writing and reading a
/// snapshot of 10,000 and 100,000 keys like Expect's, each with its last message. Run with:
/// dotnet run -c Release -- state [--folder path] [--frames 200] [--device mmcblk0]
/// </summary>
internal static class StateCost
{
    private sealed class Saved() : ModuleState(TimeProvider.System)
    {
        public override bool IsSaved => true;
    }

    // A Linux block device, such as mmcblk0, whose sectors written are counted around each run of frames.
    private static string? _device;

    // Sectors of 512 bytes the device has written since boot: field 7 of /sys/block/<device>/stat.
    private static long SectorsWritten() =>
        _device is null ? 0 : long.Parse(File.ReadAllText($"/sys/block/{_device}/stat").Split(' ', StringSplitOptions.RemoveEmptyEntries)[6]);

    public static int Run(string[] args)
    {
        var root = args.SkipWhile(a => a != "--folder").Skip(1).FirstOrDefault() ?? Path.Combine(Path.GetTempPath(), $"meep-state-cost-{Environment.ProcessId}");
        var frames = args.SkipWhile(a => a != "--frames").Skip(1).Select(int.Parse).FirstOrDefault(200);
        _device = args.SkipWhile(a => a != "--device").Skip(1).FirstOrDefault();
        Console.WriteLine($"{Environment.ProcessorCount} processors, .NET {Environment.Version}, in {root}{(Meep2.Codec.State.StateStorage.IsOnSdCard(root) ? ", on an SD card" : "")}");
        try
        {
            Frames(Path.Combine(root, "synced"), frames, sync: true, changes: 1);
            Frames(Path.Combine(root, "synced-100"), frames, sync: true, changes: 100);
            Frames(Path.Combine(root, "unsynced"), frames * 10, sync: false, changes: 1);
            foreach (var keys in new[] { 10_000, 100_000 })
            {
                Snapshot(Path.Combine(root, $"keys-{keys}"), keys, messages: true);
                Snapshot(Path.Combine(root, $"bare-{keys}"), keys, messages: false);
            }
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
        return 0;
    }

    // Frames of a value that changes, as Interval's does each tick, or of a map with many keys changing at once.
    private static void Frames(string path, int count, bool sync, int changes)
    {
        var state = new Saved();
        var map = state.Map<string, long>("m");
        var id = new ContainerId(1, "Bench", null, "m");
        var options = new WriteOptions();
        var times = new List<double>(count);
        long bytes;
        var sectors = SectorsWritten();
        using (var folder = StateFolder.Open(path, new StateFolderOptions { Sync = sync }))
        {
            var start = folder.LogBytes;
            for (var i = 0; i < count; i++)
            {
                for (var c = 0; c < changes; c++)
                    map[$"key-{c}"] = i;
                var clock = Stopwatch.StartNew();
                folder.Append([StateChunks.Write(id, map, all: false, DateTime.UtcNow, options)!]);
                times.Add(clock.Elapsed.TotalMilliseconds);
            }
            bytes = (folder.LogBytes - start) / count;
        }
        var device = _device is null ? "" : $"  device wrote {(SectorsWritten() - sectors) * 512.0 / count / 1024,6:0.0} KiB a frame";
        times.Sort();
        var total = times.Sum();
        Console.WriteLine($"{(sync ? "synced" : "unsynced"),-9} frames of {changes,3} change{(changes == 1 ? " " : "s")}: {count / (total / 1000),9:N0} frames/s  median {times[count / 2],7:0.000} ms  p99 {times[(int)(count * 0.99)],7:0.000} ms  {bytes,6:N0} B a frame{device}");
    }

    // A snapshot of keys like Expect's: written whole and synced, then the folder opened and the map restored.
    private static void Snapshot(string path, int keys, bool messages)
    {
        var state = new Saved();
        var map = state.Map<string, ExpectedKey>("keys");
        var seen = DateTime.UtcNow;
        for (var i = 0; i < keys; i++)
            map[$"device-{i}"] = new ExpectedKey(messages ? new Tick(i) { Payload = $"device-{i}" } : null, seen, seen, false, 0, null, default);
        var id = new ContainerId(1, "Expect", null, "keys");

        var clock = Stopwatch.StartNew();
        var chunk = StateChunks.Write(id, map, all: true, DateTime.UtcNow, new WriteOptions())!;
        var encoded = clock.Elapsed.TotalMilliseconds;
        var sectors = SectorsWritten();
        using (var folder = StateFolder.Open(path, new StateFolderOptions()))
        {
            clock.Restart();
            folder.Snapshot(new StateHeader { Pipeline = "bench" }, [chunk]);
        }
        var written = clock.Elapsed.TotalMilliseconds;
        var device = _device is null ? "" : $"  device wrote {(SectorsWritten() - sectors) * 512.0 / 1024 / 1024,6:0.00} MB";
        var size = Directory.GetFiles(path, "*.snapshot").Max(f => new FileInfo(f).Length);

        GC.Collect();
        var before = GC.GetTotalMemory(true);
        clock.Restart();
        SavedContainer saved;
        using (var folder = StateFolder.Open(path, new StateFolderOptions()))
            saved = folder.Saved.Containers[id];
        var read = clock.Elapsed.TotalMilliseconds;
        clock.Restart();
        var back = new Saved().Map<string, ExpectedKey>("keys");
        saved.RestoreInto(back);
        var restored = clock.Elapsed.TotalMilliseconds;
        var memory = GC.GetTotalMemory(true) - before;
        GC.KeepAlive(back);
        Console.WriteLine($"{keys,7:N0} keys{(messages ? ", messages" : ", no messages")}: encode {encoded,7:N0} ms  snapshot written {written,7:N0} ms  {size / 1024.0 / 1024,6:0.00} MB  opened {read,7:N0} ms  restored {restored,7:N0} ms  ~{memory / 1024.0 / 1024,6:0.0} MB held{device}");
    }
}
