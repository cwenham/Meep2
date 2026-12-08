using Meep2.Codec;
using Meep2.Codec.State;
using Meep2.Modules;
using Meep2.Runtime;
using Meep2.SDK.Messages;
using Meep2.SDK.State;
using Meep2.Tests.Support;

namespace Meep2.Tests;

/// <summary>The state store's containers and files (state-store.md): what's written, and what's read back after damage.</summary>
public class StateStoreTests
{
    private static readonly ContainerId Ticks = new(1, "Interval", null, "tick");
    private static readonly ContainerId Keys = new(2, "Expect", null, "keys");
    private static readonly DateTime Now = FakeTime.Start.UtcDateTime;

    private static StateFolderOptions Unsynced => new() { Sync = false };

    // A module's state that the store saves, so changes are tracked.
    private sealed class Saved(TimeProvider time) : ModuleState(time)
    {
        public override bool IsSaved => true;
    }

    private static byte[]? Chunk(ContainerId id, StateContainer container, bool all = false) =>
        StateChunks.Write(id, container, all, Now, new WriteOptions());

    [Test]
    public async Task A_map_writes_only_what_changed_and_forgets_it_once_written()
    {
        var state = new Saved(new FakeTime());
        var map = state.Map<string, long>("counts");
        await Assert.That(Chunk(Keys, map)).IsNull();

        map["a"] = 1;
        map["b"] = 2;
        var first = SavedContainer.Read(Chunk(Keys, map)!, BuildOptions.Default);
        await Assert.That(first.Count).IsEqualTo(2);
        await Assert.That(first.Version).IsEqualTo(1);
        await Assert.That(Chunk(Keys, map)).IsNull(); // written, so nothing has changed since

        map.Remove("a");
        var second = Chunk(Keys, map)!;
        var applied = new SavedState();
        applied.Apply([Chunk(Keys, map, all: true)!], whole: true, Now, BuildOptions.Default, CodecLimits.Default);
        await Assert.That(applied.Containers[Keys].Count).IsEqualTo(1);
        await Assert.That(map.Version).IsEqualTo(2);
        await Assert.That(second.Length).IsGreaterThan(0);
    }

    [Test]
    public async Task Entries_come_back_as_they_were_written_messages_times_and_all()
    {
        var state = new Saved(new FakeTime());
        var map = state.Map<string, ExpectedKey>("keys");
        var heartbeat = new Tick(7) { Payload = "bed-1" };
        var seen = new DateTime(2026, 12, 3, 9, 15, 0, DateTimeKind.Utc);
        map["bed-1"] = new ExpectedKey(heartbeat, seen, seen, true, 2, seen.AddMinutes(15), seen.AddMinutes(15));
        map["bed-2"] = new ExpectedKey(null, null, seen, false, 0, null, default);
        var marks = state.Value<IntervalMark>("tick");
        marks.Value = new IntervalMark(41, seen);

        var restored = new Saved(new FakeTime());
        var back = restored.Map<string, ExpectedKey>("keys");
        SavedContainer.Read(Chunk(Keys, map, all: true)!, BuildOptions.Default).RestoreInto(back);
        var mark = restored.Value<IntervalMark>("tick");
        SavedContainer.Read(Chunk(Ticks, marks, all: true)!, BuildOptions.Default).RestoreInto(mark);

        await Assert.That(back.IsRestored).IsTrue();
        await Assert.That(back.Count).IsEqualTo(2);
        var bed1 = back["bed-1"];
        await Assert.That(bed1.Last!.IsMade).IsFalse(); // made only when it's read
        await Assert.That(bed1.Last.Value).IsTypeOf<Tick>();
        await Assert.That(((Tick)bed1.Last.Value).Payload).IsEqualTo("bed-1");
        await Assert.That(bed1.Last.IsMade).IsTrue();
        await Assert.That(bed1.Seen).IsEqualTo(seen);
        await Assert.That(bed1.Times).IsEqualTo(2);
        await Assert.That(bed1.ReportedAt).IsEqualTo(seen.AddMinutes(15));
        await Assert.That(back["bed-2"].Last).IsNull();
        await Assert.That(back["bed-2"].Seen).IsNull();
        await Assert.That(mark.Value).IsEqualTo(new IntervalMark(41, seen));
    }

    [Test]
    public async Task A_container_no_module_has_opened_is_carried_into_a_snapshot_whole()
    {
        var state = new Saved(new FakeTime());
        var map = state.Map<string, ExpectedKey>("keys");
        var seen = new DateTime(2026, 12, 3, 9, 15, 0, DateTimeKind.Utc);
        map["a"] = new ExpectedKey(new Tick(1) { Payload = "a" }, seen, seen, false, 0, null, default);
        map["b"] = new ExpectedKey(new Tick(2) { Payload = "b" }, seen, seen, false, 0, null, default);
        var saved = SavedContainer.Read(Chunk(Keys, map, all: true)!, BuildOptions.Default);

        var carried = SavedContainer.Read(StateChunks.Rewrite(Keys, saved), BuildOptions.Default);
        var back = new Saved(new FakeTime()).Map<string, ExpectedKey>("keys");
        carried.RestoreInto(back);
        await Assert.That(carried.Version).IsEqualTo(saved.Version);
        await Assert.That(((Tick)back["a"].Last!.Value).Payload).IsEqualTo("a");
        await Assert.That(((Tick)back["b"].Last!.Value).Payload).IsEqualTo("b");
    }

    [Test]
    public async Task A_restored_message_never_read_is_written_again_as_it_was_saved()
    {
        var state = new Saved(new FakeTime());
        var map = state.Map<string, ExpectedKey>("keys");
        var seen = new DateTime(2026, 12, 3, 9, 15, 0, DateTimeKind.Utc);
        map["a"] = new ExpectedKey(new Tick(1) { Payload = "a" }, seen, seen, false, 0, null, default);
        var first = Chunk(Keys, map, all: true)!;

        var restored = new Saved(new FakeTime()).Map<string, ExpectedKey>("keys");
        SavedContainer.Read(first, BuildOptions.Default).RestoreInto(restored);
        var again = Chunk(Keys, restored, all: true)!;
        await Assert.That(restored["a"].Last!.IsMade).IsFalse(); // writing it didn't make it
        await Assert.That(again).IsEquivalentTo(first, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task An_entry_written_with_more_fields_than_are_read_still_reads()
    {
        var state = new Saved(new FakeTime());
        var wide = state.Value<Wide>("v");
        wide.Value = new Wide(5, "extra");
        var narrow = new Saved(new FakeTime()).Value<Narrow>("v");
        SavedContainer.Read(Chunk(Ticks, wide, all: true)!, BuildOptions.Default).RestoreInto(narrow);
        await Assert.That(narrow.Value.Number).IsEqualTo(5);

        // and fewer: the reader gets defaults past the end
        var fewer = new Saved(new FakeTime()).Value<Narrow>("v");
        fewer.Value = new Narrow(3);
        var wider = new Saved(new FakeTime()).Value<Wide>("v");
        SavedContainer.Read(Chunk(Ticks, fewer, all: true)!, BuildOptions.Default).RestoreInto(wider);
        await Assert.That(wider.Value).IsEqualTo(new Wide(3, null));
    }

    private readonly record struct Narrow(long Number) : IStateEntry<Narrow>
    {
        public static Narrow Read(StateReader reader) => new(reader.ReadInt64());

        public void Write(StateWriter writer) => writer.WriteInt64(Number);
    }

    private readonly record struct Wide(long Number, string? Text) : IStateEntry<Wide>
    {
        public static Wide Read(StateReader reader) => new(reader.ReadInt64(), reader.ReadString());

        public void Write(StateWriter writer)
        {
            writer.WriteInt64(Number);
            writer.WriteString(Text);
        }
    }

    [Test]
    public async Task Entries_past_their_time_to_live_are_forgotten_and_said_so()
    {
        var time = new FakeTime();
        var state = new Saved(time);
        var map = state.Map<string, int>("seen", new StateOptions { Ttl = TimeSpan.FromMinutes(5) });
        var expired = new List<string>();
        map.Expired = (key, _) => expired.Add(key);
        map["old"] = 1;
        time.Advance(TimeSpan.FromMinutes(4));
        map["new"] = 2;
        time.Advance(TimeSpan.FromMinutes(2));
        map["newer"] = 3; // a set sweeps what's due, now and then; Count reads don't
        for (var i = 0; i < 300; i++)
            map[$"k{i}"] = i;
        await Assert.That(map.ContainsKey("old")).IsFalse();
        await Assert.That(map.ContainsKey("new")).IsTrue();
        await Assert.That(expired).Contains("old");
    }

    [Test]
    public async Task A_folder_reopens_with_its_snapshot_and_the_frames_after_it()
    {
        using var temp = new TemporaryFolder();
        var path = Path.Combine(temp.Path, "p");
        var state = new Saved(new FakeTime());
        var tick = state.Value<long>("tick");
        using (var folder = StateFolder.Open(path, Unsynced))
        {
            for (var i = 1; i <= 5; i++)
            {
                tick.Value = i;
                folder.Append([Chunk(Ticks, tick)!]);
            }
        }
        using (var folder = StateFolder.Open(path, Unsynced))
        {
            await Assert.That(folder.Saved.FramesApplied).IsEqualTo(5);
            await Assert.That(Value(folder.Saved, Ticks)).IsEqualTo("5");
            folder.Snapshot(new StateHeader { Pipeline = "p" }, [Chunk(Ticks, tick, all: true)!]);
            tick.Value = 6;
            folder.Append([Chunk(Ticks, tick)!]);
        }
        using (var folder = StateFolder.Open(path, Unsynced))
        {
            await Assert.That(folder.Generation).IsEqualTo(2);
            await Assert.That(folder.Saved.FramesApplied).IsEqualTo(1);
            await Assert.That(Value(folder.Saved, Ticks)).IsEqualTo("6");
            folder.Snapshot(new StateHeader { Pipeline = "p" }, [Chunk(Ticks, tick, all: true)!]);
        }

        // the generation before is kept as a fallback, and the one before that is gone
        var files = Directory.GetFiles(path).Select(f => Path.GetFileName(f)!).Order().ToList();
        await Assert.That(files).IsEquivalentTo(new[] { "00000002.log", "00000002.snapshot", "00000003.log", "00000003.snapshot", "lock", "owner" });
    }

    [Test]
    public async Task A_second_opener_is_refused_while_the_first_has_it()
    {
        using var temp = new TemporaryFolder();
        var path = Path.Combine(temp.Path, "p");
        using var first = StateFolder.Open(path, Unsynced);
        await Assert.That(() => StateFolder.Open(path, Unsynced)).Throws<StateFolderLockedException>();
        await Assert.That(() => StateFolder.Clear(path)).Throws<StateFolderLockedException>();
        _ = StateFolder.Read(path); // reading doesn't need it
    }

    [Test]
    public async Task A_new_folder_s_first_snapshot_carries_its_pipeline_s_text()
    {
        // Frames written after it are matched to the next text through it, if the process is killed before another.
        using var temp = new TemporaryFolder();
        var path = Path.Combine(temp.Path, "p");
        var tick = new Saved(new FakeTime()).Value<long>("tick");
        using (var folder = StateFolder.Open(path, Unsynced with { About = new StateHeader { Pipeline = "p", Text = "Interval 1s" } }))
        {
            tick.Value = 1;
            folder.Append([Chunk(Ticks, tick)!]);
        }
        var saved = StateFolder.Read(path);
        await Assert.That(saved.Header?.Text).IsEqualTo("Interval 1s");
        await Assert.That(saved.Header?.Pipeline).IsEqualTo("p");
        await Assert.That(saved.FramesApplied).IsEqualTo(1);
    }

    [Test]
    public async Task A_log_cut_off_anywhere_keeps_every_whole_frame_before_the_cut()
    {
        using var temp = new TemporaryFolder();
        var path = Path.Combine(temp.Path, "p");
        var tick = new Saved(new FakeTime()).Value<long>("tick");
        var ends = new List<long>();
        using (var folder = StateFolder.Open(path, Unsynced))
        {
            for (var i = 1; i <= 4; i++)
            {
                tick.Value = i * 1000;
                folder.Append([Chunk(Ticks, tick)!]);
                ends.Add(folder.LogBytes);
            }
        }
        var log = Path.Combine(path, "00000001.log");
        var whole = await File.ReadAllBytesAsync(log);
        await Assert.That(whole.Length).IsEqualTo(StateLog.Step); // room made ahead of the frames
        var copy = Path.Combine(temp.Path, "copy");
        // Cut off at each byte, as a crash between growing the file and writing would; and zeroed from each byte, as a
        // crash part way through writing into the room made ahead would.
        var cuts = Enumerable.Range(0, (int)ends[^1] + StateFile.BlockHead).Select(cut => (cut, zeroed: false))
            .Concat(Enumerable.Range(0, (int)ends[^1] + 1).Select(cut => (cut, zeroed: true)))
            .Append((whole.Length, false));
        foreach (var (cut, zeroed) in cuts)
        {
            Directory.CreateDirectory(copy);
            File.Copy(Path.Combine(path, "00000001.snapshot"), Path.Combine(copy, "00000001.snapshot"), true);
            var bytes = zeroed ? [.. whole[..cut], .. new byte[whole.Length - cut]] : whole[..cut];
            await File.WriteAllBytesAsync(Path.Combine(copy, "00000001.log"), bytes);
            using (var folder = StateFolder.Open(copy, Unsynced))
            {
                var frames = ends.Count(end => end <= cut);
                await Assert.That(folder.Saved.FramesApplied).IsEqualTo(frames);
                await Assert.That(Value(folder.Saved, Ticks)).IsEqualTo(frames == 0 ? null : (frames * 1000).ToString(System.Globalization.CultureInfo.InvariantCulture));
                await Assert.That(folder.Saved.Notices.Any(n => n.Contains("damaged", StringComparison.OrdinalIgnoreCase))).IsFalse();
            }
            Directory.Delete(copy, recursive: true);
        }
    }

    [Test]
    public async Task A_changed_byte_in_the_middle_of_the_log_keeps_what_came_before_and_sets_the_file_aside()
    {
        using var temp = new TemporaryFolder();
        var path = Path.Combine(temp.Path, "p");
        var tick = new Saved(new FakeTime()).Value<long>("tick");
        var ends = new List<long>();
        using (var folder = StateFolder.Open(path, Unsynced))
        {
            for (var i = 1; i <= 3; i++)
            {
                tick.Value = i;
                folder.Append([Chunk(Ticks, tick)!]);
                ends.Add(folder.LogBytes);
            }
        }
        var log = Path.Combine(path, "00000001.log");
        var bytes = await File.ReadAllBytesAsync(log);
        bytes[(int)ends[1] - 2] ^= 0x40; // inside the second frame
        await File.WriteAllBytesAsync(log, bytes);

        using (var folder = StateFolder.Open(path, Unsynced))
        {
            await Assert.That(folder.Saved.FramesApplied).IsEqualTo(1);
            await Assert.That(Value(folder.Saved, Ticks)).IsEqualTo("1");
            await Assert.That(folder.Saved.Notices).IsNotEmpty();
        }
        await Assert.That(Directory.GetFiles(path, "*.damaged-*")).IsNotEmpty();
    }

    [Test]
    public async Task A_damaged_snapshot_falls_back_to_the_generation_before()
    {
        using var temp = new TemporaryFolder();
        var path = Path.Combine(temp.Path, "p");
        var tick = new Saved(new FakeTime()).Value<long>("tick");
        using (var folder = StateFolder.Open(path, Unsynced))
        {
            tick.Value = 1;
            folder.Snapshot(new StateHeader { Pipeline = "p" }, [Chunk(Ticks, tick, all: true)!]);
            tick.Value = 2;
            folder.Append([Chunk(Ticks, tick)!]);
            tick.Value = 3;
            folder.Snapshot(new StateHeader { Pipeline = "p" }, [Chunk(Ticks, tick, all: true)!]);
        }
        var newest = Path.Combine(path, "00000003.snapshot");
        var bytes = await File.ReadAllBytesAsync(newest);
        bytes[^3] ^= 0xFF;
        await File.WriteAllBytesAsync(newest, bytes);

        using var reopened = StateFolder.Open(path, Unsynced);
        await Assert.That(Value(reopened.Saved, Ticks)).IsEqualTo("2"); // generation 2 with its log
        await Assert.That(reopened.Saved.Notices).IsNotEmpty();
    }

    [Test]
    public async Task With_state_damaged_stop_a_damaged_log_is_left_as_it_was_and_the_folder_is_not_opened()
    {
        using var temp = new TemporaryFolder();
        var path = Path.Combine(temp.Path, "p");
        var tick = new Saved(new FakeTime()).Value<long>("tick");
        var ends = new List<long>();
        using (var folder = StateFolder.Open(path, Unsynced))
        {
            for (var i = 1; i <= 3; i++)
            {
                tick.Value = i;
                folder.Append([Chunk(Ticks, tick)!]);
                ends.Add(folder.LogBytes);
            }
        }
        var log = Path.Combine(path, "00000001.log");
        var bytes = await File.ReadAllBytesAsync(log);
        bytes[(int)ends[1] - 2] ^= 0x40;
        await File.WriteAllBytesAsync(log, bytes);
        var stop = Unsynced with { Damaged = StateDamaged.Stop };

        var refused = Assert.Throws<StateDamagedException>(() => StateFolder.Open(path, stop).Dispose());

        await Assert.That(refused.Damage.Count).IsEqualTo(1);
        await Assert.That(refused.Message).Contains("00000001.log");
        await Assert.That(refused.Message).Contains("meep state clear");
        await Assert.That(await File.ReadAllBytesAsync(log)).IsEquivalentTo(bytes);
        await Assert.That(Directory.GetFiles(path, "*.damaged-*")).IsEmpty();

        // Cleared, it opens empty; and the lock was let go.
        StateFolder.Clear(path);
        using var cleared = StateFolder.Open(path, stop);
        await Assert.That(cleared.Saved.Containers).IsEmpty();
    }

    [Test]
    public async Task With_state_damaged_stop_a_damaged_snapshot_is_not_fallen_back_from()
    {
        using var temp = new TemporaryFolder();
        var path = Path.Combine(temp.Path, "p");
        var tick = new Saved(new FakeTime()).Value<long>("tick");
        using (var folder = StateFolder.Open(path, Unsynced))
        {
            tick.Value = 1;
            folder.Snapshot(new StateHeader { Pipeline = "p" }, [Chunk(Ticks, tick, all: true)!]);
        }
        var newest = Path.Combine(path, "00000002.snapshot");
        var bytes = await File.ReadAllBytesAsync(newest);
        bytes[^3] ^= 0xFF;
        await File.WriteAllBytesAsync(newest, bytes);

        Assert.Throws<StateDamagedException>(() => StateFolder.Open(path, Unsynced with { Damaged = StateDamaged.Stop }).Dispose());

        await Assert.That(File.Exists(newest)).IsTrue();
        await Assert.That(Directory.GetFiles(path, "*.damaged-*")).IsEmpty();
    }

    [Test]
    public async Task With_state_damaged_stop_a_write_cut_short_at_the_end_is_still_cut_off()
    {
        using var temp = new TemporaryFolder();
        var path = Path.Combine(temp.Path, "p");
        var tick = new Saved(new FakeTime()).Value<long>("tick");
        long end;
        using (var folder = StateFolder.Open(path, Unsynced))
        {
            tick.Value = 1;
            folder.Append([Chunk(Ticks, tick)!]);
            end = folder.LogBytes;
        }
        var log = Path.Combine(path, "00000001.log");
        await using (var file = new FileStream(log, FileMode.Open, FileAccess.Write))
        {
            file.Position = end;
            file.Write([StateFolder.FrameBlock, 0x00, 0x00, 0x00, 0x40, 0x01, 0x02]); // a frame's start, and no more
        }

        using var reopened = StateFolder.Open(path, Unsynced with { Damaged = StateDamaged.Stop });
        await Assert.That(Value(reopened.Saved, Ticks)).IsEqualTo("1");
        await Assert.That(reopened.Saved.Damage).IsEmpty();
    }

    [Test]
    public async Task A_folder_s_device_is_the_one_mounted_at_the_longest_folder_that_holds_it()
    {
        string[] mountinfo =
        [
            "22 1 179:2 / / rw,noatime shared:1 - ext4 /dev/root rw",
            "25 22 0:23 / /proc rw shared:12 - proc proc rw",
            "30 22 8:1 / /mnt/usb rw shared:5 - ext4 /dev/sda1 rw",
            "31 22 8:17 / /mnt/my\\040disk rw shared:6 - ext4 /dev/sdb1 rw",
        ];

        await Assert.That(StateStorage.DeviceOf("/home/pi/.meep/state/p", mountinfo)).IsEqualTo("179:2");
        await Assert.That(StateStorage.DeviceOf("/mnt/usb/state", mountinfo)).IsEqualTo("8:1");
        await Assert.That(StateStorage.DeviceOf("/mnt/usb", mountinfo)).IsEqualTo("8:1");
        await Assert.That(StateStorage.DeviceOf("/mnt/usbx/state", mountinfo)).IsEqualTo("179:2");
        await Assert.That(StateStorage.DeviceOf("/mnt/my disk/state", mountinfo)).IsEqualTo("8:17");
    }

    [Test]
    public async Task Without_state_flush_set_the_store_writes_every_second_or_every_five_on_an_SD_card()
    {
        using var temp = new TemporaryFolder();
        var unset = new StateSettings();
        var set = new StateSettings { Flush = TimeSpan.FromMilliseconds(250) };

        await Assert.That(unset.FlushFor(temp.Path)).IsEqualTo(StateStorage.IsOnSdCard(temp.Path) ? TimeSpan.FromSeconds(5) : TimeSpan.FromSeconds(1));
        await Assert.That(set.FlushFor(temp.Path)).IsEqualTo(TimeSpan.FromMilliseconds(250));
    }

    [Test]
    public async Task A_frame_whose_version_does_not_follow_stops_the_log_there()
    {
        using var temp = new TemporaryFolder();
        var path = Path.Combine(temp.Path, "p");
        var state = new Saved(new FakeTime());
        var tick = state.Value<long>("tick");
        using (var folder = StateFolder.Open(path, Unsynced))
        {
            tick.Value = 1;
            folder.Append([Chunk(Ticks, tick)!]);
            tick.Value = 2;
            _ = Chunk(Ticks, tick); // written nowhere: the next frame skips a version
            tick.Value = 3;
            folder.Append([Chunk(Ticks, tick)!]);
        }
        using var reopened = StateFolder.Open(path, Unsynced);
        await Assert.That(Value(reopened.Saved, Ticks)).IsEqualTo("1");
        await Assert.That(reopened.Saved.Notices).IsNotEmpty();
    }

    [Test]
    public async Task Forgetting_one_container_keeps_the_others()
    {
        using var temp = new TemporaryFolder();
        var path = Path.Combine(temp.Path, "p");
        var state = new Saved(new FakeTime());
        var tick = state.Value<long>("tick");
        var keys = state.Map<string, long>("keys");
        tick.Value = 4;
        keys["a"] = 1;
        keys["b"] = 2;
        using (var folder = StateFolder.Open(path, Unsynced))
            folder.Append([Chunk(Ticks, tick)!, Chunk(Keys, keys)!]);

        var forgot = StateFolder.Forget(path, id => id.Number == 2, Unsynced);
        await Assert.That(forgot).IsEquivalentTo(new[] { Keys });
        var read = StateFolder.Read(path, Unsynced);
        await Assert.That(read.Containers[Keys].Count).IsEqualTo(0);
        await Assert.That(Value(read, Ticks)).IsEqualTo("4");

        StateFolder.Clear(path);
        await Assert.That(StateFolder.Read(path, Unsynced).Containers).IsEmpty();
    }

    [Test]
    public async Task A_snapshot_cut_short_at_each_step_opens_to_the_newest_whole_state()
    {
        using var temp = new TemporaryFolder();
        var path = Path.Combine(temp.Path, "p");
        var tick = new Saved(new FakeTime()).Value<long>("tick");
        using (var folder = StateFolder.Open(path, Unsynced))
        {
            tick.Value = 1;
            folder.Append([Chunk(Ticks, tick)!]);
            tick.Value = 2;
            folder.Snapshot(new StateHeader { Pipeline = "p" }, [Chunk(Ticks, tick, all: true)!]);
        }

        // Killed while writing the temporary file: it's thrown away, and generation 2 is read.
        var snapshot = Path.Combine(path, "00000002.snapshot");
        await File.WriteAllBytesAsync(Path.Combine(path, "00000003.snapshot.tmp"), (await File.ReadAllBytesAsync(snapshot))[..20]);
        using (var folder = StateFolder.Open(path, Unsynced))
            await Assert.That(Value(folder.Saved, Ticks)).IsEqualTo("2");
        await Assert.That(Directory.GetFiles(path, "*.tmp")).IsEmpty();

        // Killed after the rename, before the new log was made: the new snapshot is read, and its log made.
        File.Copy(snapshot, Path.Combine(path, "00000003.snapshot"));
        using (var folder = StateFolder.Open(path, Unsynced))
        {
            await Assert.That(folder.Generation).IsEqualTo(3);
            await Assert.That(Value(folder.Saved, Ticks)).IsEqualTo("2");
            tick.Value = 3;
            folder.Append([Chunk(Ticks, tick)!]);
        }
        using (var folder = StateFolder.Open(path, Unsynced))
            await Assert.That(Value(folder.Saved, Ticks)).IsEqualTo("3");
    }

    [Test]
    public async Task Pipeline_names_make_safe_folder_names()
    {
        await Assert.That(Path.GetFileName(StateFolder.For("/m", "greenhouse"))).IsEqualTo("greenhouse");
        await Assert.That(Path.GetFileName(StateFolder.For("/m", "../x y"))).IsEqualTo("%2E.%2Fx%20y");
        await Assert.That(Path.GetDirectoryName(StateFolder.For("/m", "a"))).IsEqualTo(Path.Combine("/m", "state"));
    }

    // A saved container's one value, as show --json writes it.
    private static string? Value(SavedState saved, ContainerId id) =>
        saved.Containers.TryGetValue(id, out var container) ? container.DescribeJson(Meep2.Daemon.MessageJson.Write).Select(e => e.Value.GetRawText()).SingleOrDefault() : null;
}
