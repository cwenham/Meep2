using Meep2.Codec;
using Meep2.Codec.State;
using Meep2.Daemon.Raft;
using Meep2.Raft;
using Meep2.Tests.Support;

namespace Meep2.Tests.Raft;

/// <summary>Raft's CBOR, and its folder: what's saved comes back, a torn end is cut off, and damage stops it.</summary>
public sealed class RaftStorageTests
{
    private static readonly Configuration s_three = new(
    [
        new Member("a", MemberRole.Voter, "meep://a.local:7380/@raft", "SHA256:a"),
        new Member("b", MemberRole.Learner, "meep://b.local:7380/@raft", "SHA256:b", MemberRole.Witness),
        new Member("c", MemberRole.Witness, "meep://c.local:7380/@raft", "SHA256:c"),
    ], new GroupTiming(150, 900, Lease: true));

    private static Entry Note(long term, long index, string text) =>
        Entry.Command("note", System.Text.Encoding.UTF8.GetBytes(text), new ClientStamp(Guid.NewGuid(), index, index - 1)) with { Term = term, Index = index };

    [Test]
    public async Task Every_kind_of_message_comes_back_as_it_was_written()
    {
        var meta = new SnapshotMeta(40, 3, s_three);
        RaftMessage[] messages =
        [
            new(MessageKind.Append, "a", "b", 4) { Index = 41, LogTerm = 3, Commit = 40, Entries = [Note(4, 42, "x"), new Entry(4, 43, EntryKind.Configuration) { Configuration = s_three }, new Entry(4, 44, EntryKind.NoOp)] },
            new(MessageKind.AppendResponse, "b", "a", 4) { Index = 44, Reject = true, Hint = 12, HintTerm = 2 },
            new(MessageKind.Vote, "c", "a", 5) { Index = 44, LogTerm = 4, Transfer = true },
            new(MessageKind.Snapshot, "a", "c", 5) { Chunk = new SnapshotChunk(meta, 256, 1000, new byte[] { 1, 2, 3 }) },
            new(MessageKind.HeartbeatResponse, "b", "a", 5) { Context = 77 },
        ];

        var read = RaftWire.ReadBatch(RaftWire.WriteBatch(messages));

        await Assert.That(read.Count).IsEqualTo(messages.Length);
        for (var i = 0; i < messages.Length; i++)
            await Assert.That(read[i].ToString()).IsEqualTo(messages[i].ToString());
        await Assert.That(read[0].Entries[0].Client).IsEqualTo(messages[0].Entries[0].Client);
        await Assert.That(read[0].Entries[0].Data.ToArray()).IsEquivalentTo(messages[0].Entries[0].Data.ToArray());
        await Assert.That(read[0].Entries[1].Configuration!.Same(s_three)).IsTrue();
        await Assert.That(read[0].Entries[1].Configuration!.Find("b")!.Becomes).IsEqualTo(MemberRole.Witness);
        await Assert.That(read[3].Chunk!.Meta.Configuration.Same(s_three)).IsTrue();
        await Assert.That(read[3].Chunk!.Data.ToArray()).IsEquivalentTo(new byte[] { 1, 2, 3 });
        await Assert.That(RaftWire.ReadHardState(RaftWire.WriteHardState(new HardState(9, "c", 40)))).IsEqualTo(new HardState(9, "c", 40));
        await Assert.That(RaftWire.ReadHardState(RaftWire.WriteHardState(new HardState(9, null, 0)))).IsEqualTo(new HardState(9, null, 0));
    }

    [Test]
    public async Task A_message_that_cant_be_read_says_so_rather_than_being_half_read()
    {
        var good = RaftWire.WriteBatch([new RaftMessage(MessageKind.Heartbeat, "a", "b", 1)]);
        await Assert.That(() => RaftWire.ReadBatch(good.AsMemory(0, good.Length - 2))).Throws<RecordingFormatException>();
        await Assert.That(() => RaftWire.ReadBatch(new byte[] { 0x81, 0x18, 0x63 })).Throws<RecordingFormatException>();
        // A kind this Meep doesn't know.
        var strange = RaftWire.WriteBatch([new RaftMessage((MessageKind)99, "a", "b", 1)]);
        await Assert.That(() => RaftWire.ReadBatch(strange)).Throws<RecordingFormatException>();
    }

    [Test]
    public async Task What_a_ready_saves_is_what_opening_reads_back()
    {
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.Path, "raft");
        using (var disk = RaftDisk.Create(path, RaftStart.New(s_three), sync: false))
        {
            disk.Save(new Ready { HardState = new HardState(2, "a", 0), MustSync = true, Entries = [Note(2, 1, "one"), Note(2, 2, "two"), Note(2, 3, "three")] });
            disk.Save(new Ready { HardState = new HardState(2, "a", 2) });
            // A new leader's entries replace the tail from index 3.
            disk.Save(new Ready { HardState = new HardState(3, "b", 2), MustSync = true, Entries = [Note(3, 3, "three again"), Note(3, 4, "four")] });
        }
        using var again = RaftDisk.Open(path, sync: false);
        var start = again.Start;
        await Assert.That(start.HardState).IsEqualTo(new HardState(3, "b", 2));
        await Assert.That(start.Entries.Select(e => (e.Index, e.Term))).IsEquivalentTo([(1L, 2L), (2L, 2L), (3L, 3L), (4L, 3L)]);
        await Assert.That(System.Text.Encoding.UTF8.GetString(start.Entries[2].Data.Span)).IsEqualTo("three again");
        await Assert.That(start.Snapshot.Meta.Configuration.Same(s_three)).IsTrue();
    }

    [Test]
    public async Task A_change_of_commit_alone_is_written_without_a_sync()
    {
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.Path, "raft");
        using (var disk = RaftDisk.Create(path, RaftStart.New(s_three), sync: true))
        {
            var before = disk.Syncs;
            disk.Save(new Ready { HardState = new HardState(2, "a", 0), MustSync = true, Entries = [Note(2, 1, "one"), Note(2, 2, "two")] });
            await Assert.That(disk.Syncs).IsEqualTo(before + 1);
            disk.Save(new Ready { HardState = new HardState(2, "a", 2) });
            await Assert.That(disk.Syncs).IsEqualTo(before + 1);
        }
        using var again = RaftDisk.Open(path, sync: true);
        await Assert.That(again.Start.HardState).IsEqualTo(new HardState(2, "a", 2));
    }

    [Test]
    public async Task A_write_cut_short_at_the_end_is_dropped_and_the_rest_kept()
    {
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.Path, "raft");
        using (var disk = RaftDisk.Create(path, RaftStart.New(s_three), sync: false))
        {
            disk.Save(new Ready { HardState = new HardState(1, "a", 0), MustSync = true, Entries = [Note(1, 1, "kept")] });
            disk.Save(new Ready { HardState = new HardState(1, "a", 0), MustSync = true, Entries = [Note(1, 2, string.Concat(Enumerable.Range(0, 20).Select(_ => Guid.NewGuid())))] });
        }
        var log = Directory.GetFiles(path, "*.log").Single();
        var blocks = StateFile.Read(log, CodecLimits.Default);
        // Cut the last write's entries block in half, as a crash mid-write would.
        using (var file = new FileStream(log, FileMode.Open))
            file.SetLength(blocks.Read[^2].Position + 20);

        using var again = RaftDisk.Open(path, sync: false);
        await Assert.That(again.Start.Entries.Select(e => e.Index)).IsEquivalentTo([1L]);
        await Assert.That(again.Start.HardState.Term).IsEqualTo(1);
        again.Save(new Ready { HardState = new HardState(2, null, 0), MustSync = true, Entries = [Note(2, 2, "after")] });
        again.Dispose();
        using var third = RaftDisk.Open(path, sync: false);
        await Assert.That(third.Start.Entries.Select(e => (e.Index, e.Term))).IsEquivalentTo([(1L, 1L), (2L, 2L)]);
    }

    [Test]
    public async Task A_damaged_block_before_the_end_stops_raft_from_opening()
    {
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.Path, "raft");
        using (var disk = RaftDisk.Create(path, RaftStart.New(s_three), sync: false))
        {
            disk.Save(new Ready { HardState = new HardState(1, "a", 0), MustSync = true, Entries = [Note(1, 1, new string('a', 50))] });
            disk.Save(new Ready { HardState = new HardState(1, "a", 1), MustSync = true, Entries = [Note(1, 2, "b")] });
        }
        var log = Directory.GetFiles(path, "*.log").Single();
        var blocks = StateFile.Read(log, CodecLimits.Default);
        var bytes = File.ReadAllBytes(log);
        bytes[blocks.Read[1].Position + StateFile.BlockHead + 3] ^= 0xFF;
        File.WriteAllBytes(log, bytes);

        await Assert.That(() => RaftDisk.Open(path, sync: false)).Throws<RaftDamagedException>();
    }

    [Test]
    public async Task A_new_generation_keeps_the_snapshot_the_hard_state_and_the_entries_after_it()
    {
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.Path, "raft");
        using (var disk = RaftDisk.Create(path, RaftStart.New(s_three), sync: false))
        {
            disk.Save(new Ready { HardState = new HardState(4, "c", 3), MustSync = true, Entries = [.. Enumerable.Range(1, 6).Select(i => Note(4, i, $"n{i}"))] });
            disk.NewGeneration(new Snapshot(new SnapshotMeta(3, 4, s_three), new byte[3_000_000]), [.. Enumerable.Range(1, 6).Select(i => Note(4, i, $"n{i}"))]);
            await Assert.That(disk.Generation).IsEqualTo(2);
            disk.Save(new Ready { Entries = [Note(4, 7, "n7")], MustSync = true });
        }
        await Assert.That(Directory.GetFiles(path, "00000001.*")).IsEmpty().Because("the generation before is let go");
        using var again = RaftDisk.Open(path, sync: false);
        await Assert.That(again.Start.Snapshot.Meta.Index).IsEqualTo(3);
        await Assert.That(again.Start.Snapshot.Data.Length).IsEqualTo(3_000_000);
        await Assert.That(again.Start.HardState).IsEqualTo(new HardState(4, "c", 3));
        await Assert.That(again.Start.Entries.Select(e => e.Index)).IsEquivalentTo([4L, 5L, 6L, 7L]);
    }

    [Test]
    public async Task Only_one_process_has_the_folder_at_once()
    {
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.Path, "raft");
        using var disk = RaftDisk.Create(path, RaftStart.New(s_three), sync: false);
        await Assert.That(() => RaftDisk.Open(path, sync: false)).Throws<StateFolderLockedException>();
    }

    [Test]
    public async Task A_node_restarted_from_its_folder_carries_on_where_it_was()
    {
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.Path, "raft");
        var one = new Configuration([new Member("solo", MemberRole.Voter)]);
        var disk = RaftDisk.Create(path, RaftStart.New(one), sync: false);
        var node = new RaftNode(new RaftOptions { Id = "solo", Random = new Random(1) }, disk.Start);
        void Drain()
        {
            while (node.HasReady)
            {
                disk.Save(node.TakeReady());
                node.Advance();
            }
        }
        for (var i = 0; i < 200 && node.Role != RaftRole.Leader; i++)
        {
            node.Tick();
            Drain();
        }
        await Assert.That(node.Role).IsEqualTo(RaftRole.Leader);
        for (var i = 0; i < 5; i++)
        {
            node.Propose(Entry.Command("note", new byte[] { (byte)i }));
            Drain();
        }
        var (term, last, committed) = (node.Term, node.LastIndex, node.Committed);
        disk.Dispose();

        using var again = RaftDisk.Open(path, sync: false);
        var restarted = new RaftNode(new RaftOptions { Id = "solo", Random = new Random(2) }, again.Start);
        await Assert.That(restarted.Term).IsEqualTo(term);
        await Assert.That(restarted.LastIndex).IsEqualTo(last);
        await Assert.That(restarted.Committed).IsEqualTo(committed);
        await Assert.That(restarted.Vote).IsEqualTo("solo");
    }
}
