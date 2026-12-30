using Meep2.Codec;
using Meep2.Codec.State;
using Meep2.Modules;
using Meep2.Runtime;
using Meep2.SDK.State;
using Meep2.Tests.Support;

namespace Meep2.Tests;

/// <summary>
/// A standby follower's state folder (standby.md): it takes a leader's snapshot and frames as they came, refuses what
/// doesn't follow on, and moves times by the clocks' offset without touching the messages it holds.
/// </summary>
public class StandbyStateTests
{
    private static readonly ContainerId Keys = new(2, "Expect", null, "keys");
    private static readonly ContainerId Local = new(3, "Expect", null, "local");
    private static readonly DateTime Now = FakeTime.Start.UtcDateTime;

    private sealed class Saved(TimeProvider time) : ModuleState(time)
    {
        public override bool IsSaved => true;
    }

    private static StateFolderOptions Leader(long epoch) => new() { Sync = false, Epoch = epoch };

    private static StateFolderOptions Follower => new() { Sync = false, Follower = true };

    private static byte[] Chunk(ContainerId id, StateContainer container) => StateChunks.Write(id, container, false, Now, new WriteOptions())!;

    [Test]
    public async Task A_follower_takes_the_leaders_snapshot_and_frames_and_keeps_them_over_a_reopen()
    {
        using var temp = new TemporaryFolder();
        var state = new Saved(new FakeTime());
        var counts = state.Map<string, long>("keys");
        var written = new List<byte[]>();
        using (var leader = StateFolder.Open(Path.Combine(temp.Path, "leader"), Leader(7)))
        {
            counts["a"] = 1;
            leader.Append([Chunk(Keys, counts)]);
            var snapshot = leader.ReadNewest();

            using var follower = StateFolder.Open(Path.Combine(temp.Path, "follower"), Follower);
            follower.Install(snapshot.Header, [.. snapshot.Containers.Select(c => (ReadOnlyMemory<byte>)c)]);
            foreach (var frame in snapshot.Frames)
                await Assert.That(follower.Follow(frame)).IsEqualTo(FollowResult.Applied);

            for (var i = 0; i < 5; i++)
            {
                counts[$"k{i}"] = i;
                written.AddRange(leader.Append([Chunk(Keys, counts)]));
            }
            await Assert.That(follower.Follow(written[0])).IsEqualTo(FollowResult.Applied);
            await Assert.That(follower.Follow(written[0])).IsEqualTo(FollowResult.Had);
            await Assert.That(follower.Follow(written[2])).IsEqualTo(FollowResult.Gap);
            foreach (var frame in written.Skip(1))
                await Assert.That(follower.Follow(frame)).IsEqualTo(FollowResult.Applied);
            await Assert.That((follower.Epoch, follower.Sequence)).IsEqualTo((leader.Epoch, leader.Sequence));
            await Assert.That(follower.Saved.Containers[Keys].Count).IsEqualTo(6);
            await Assert.That(follower.Saved.Containers[Keys].Version).IsEqualTo(counts.Version);
        }

        // Opened again as a follower, its epoch is the last frame's, so the leader's next frame still follows on.
        using var reopened = StateFolder.Open(Path.Combine(temp.Path, "follower"), Follower);
        await Assert.That((reopened.Epoch, reopened.Sequence)).IsEqualTo((7L, 6L));
        await Assert.That(reopened.Saved.Containers[Keys].Count).IsEqualTo(6);
        counts["z"] = 9;
        var older = StateFrames.Encode(6, 7, Now.Ticks, [Chunk(Keys, counts)]);
        await Assert.That(reopened.Follow(older)).IsEqualTo(FollowResult.Stale);
    }

    [Test]
    public async Task A_frame_whose_container_doesnt_follow_on_is_a_gap()
    {
        using var temp = new TemporaryFolder();
        var state = new Saved(new FakeTime());
        var counts = state.Map<string, long>("keys");
        using var follower = StateFolder.Open(Path.Combine(temp.Path, "follower"), Follower);
        counts["a"] = 1;
        _ = Chunk(Keys, counts); // version 1, never sent
        counts["b"] = 2;
        var second = StateFrames.Encode(follower.Epoch, follower.Sequence + 1, Now.Ticks, [Chunk(Keys, counts)]);
        await Assert.That(follower.Follow(second)).IsEqualTo(FollowResult.Gap).Because("the container's version 2 doesn't follow on from none");
    }

    [Test]
    [Arguments(5L, 10L, 5L, 11L, FollowResult.Applied)]
    [Arguments(5L, 10L, 5L, 10L, FollowResult.Had)]
    [Arguments(5L, 10L, 5L, 3L, FollowResult.Had)]
    [Arguments(5L, 10L, 5L, 12L, FollowResult.Gap)]
    [Arguments(5L, 10L, 8L, 11L, FollowResult.Applied)] // a new leader that carried on from the same frame
    [Arguments(5L, 10L, 8L, 10L, FollowResult.Gap)] // a new leader that didn't have this frame: a snapshot mends it
    [Arguments(5L, 10L, 4L, 11L, FollowResult.Stale)]
    public async Task Where_a_frame_falls(long epoch, long sequence, long frameEpoch, long frameSequence, FollowResult expected) =>
        await Assert.That(StateFolder.Place(epoch, sequence, frameEpoch, frameSequence)).IsEqualTo(expected);

    [Test]
    public async Task A_follower_catches_up_from_the_log_only_from_a_position_it_names()
    {
        (long, long)[] frames = [(5, 11), (5, 12), (8, 13)];
        await Assert.That(StateGeneration.CatchUpFrom(5, 10, frames, 5, 10)).IsEqualTo(0);
        await Assert.That(StateGeneration.CatchUpFrom(5, 10, frames, 5, 12)).IsEqualTo(2);
        await Assert.That(StateGeneration.CatchUpFrom(5, 10, frames, 8, 13)).IsEqualTo(3);
        await Assert.That(StateGeneration.CatchUpFrom(5, 10, frames, 6, 12)).IsNull().Because("frame 12 of epoch 6 was another leader's");
        await Assert.That(StateGeneration.CatchUpFrom(5, 10, frames, 5, 9)).IsNull().Because("it's before the snapshot");
    }

    [Test]
    public async Task Times_move_by_the_offset_and_messages_stay_as_they_were()
    {
        var state = new Saved(new FakeTime());
        var keys = state.Map<string, ExpectedKey>("keys");
        var heartbeat = new Tick(7) { Payload = "bed-1" };
        var seen = new DateTime(2026, 12, 10, 9, 15, 0, DateTimeKind.Utc);
        keys["bed-1"] = new ExpectedKey(heartbeat, seen, seen, true, 2, seen.AddMinutes(15), seen.AddMinutes(15));
        var chunk = Chunk(Keys, keys);

        var shifted = StateFrames.ShiftTimes(chunk, -TimeSpan.FromHours(1).Ticks);
        var back = new Saved(new FakeTime()).Map<string, ExpectedKey>("keys");
        SavedContainer.Read(shifted, BuildOptions.Default).RestoreInto(back);
        await Assert.That(back["bed-1"].Seen).IsEqualTo(seen.AddHours(-1));
        await Assert.That(back["bed-1"].ReportedAt).IsEqualTo(seen.AddMinutes(15).AddHours(-1));
        await Assert.That(back["bed-1"].Last!.Value.Created).IsEqualTo(heartbeat.Created).Because("a held message is what it was");
        await Assert.That(((Tick)back["bed-1"].Last!.Value).Payload).IsEqualTo("bed-1");
        await Assert.That(StateFrames.ShiftTimes(chunk, 0)).IsEquivalentTo(chunk);
    }

    [Test]
    public async Task Local_containers_are_left_out_of_frames_sent_to_followers()
    {
        var state = new Saved(new FakeTime());
        var shared = state.Map<string, long>("keys");
        var local = state.Map<string, long>("local");
        shared["a"] = 1;
        local["b"] = 2;
        var payload = StateFrames.Encode(3, 4, Now.Ticks, [Chunk(Keys, shared), Chunk(Local, local)]);
        var kept = StateFrames.Decode(StateFrames.Keeping(payload, chunk => chunk.Id != Local));
        await Assert.That(kept.Changes.Select(c => StateFrames.IdOf(c))).IsEquivalentTo([Keys]);
        await Assert.That((kept.Epoch, kept.Sequence)).IsEqualTo((3L, 4L));
        await Assert.That(StateFrames.Keeping(payload, _ => true).ToArray()).IsEquivalentTo(payload);
    }
}
