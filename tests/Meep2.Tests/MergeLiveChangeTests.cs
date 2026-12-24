using Meep2.Runtime;
using Meep2.SDK.State;
using Meep2.Tests.Support;

namespace Meep2.Tests;

/// <summary>
/// A pipeline starts and stops merging as it starts and stops, so a live change to <c>merge = on</c> waits for a
/// restart (merging.md, "Found along the way"), and says so.
/// </summary>
public sealed class MergeLiveChangeTests : IDisposable
{
    private const string Alone = "Interval 1d @state=none\n    Sink";
    private const string Merged = "defaults\n    merge = on\n" + Alone;

    private readonly TemporaryFolder _temp = new();
    private readonly Group _group = new();

    public void Dispose() => _temp.Dispose();

    // A group with nobody else in it, which counts the pipelines merging.
    private sealed class Group : IMergeGroup
    {
        public int Merging;

        public MergeMembership Join(MergedPipeline pipeline)
        {
            Interlocked.Increment(ref Merging);
            return new Membership(this);
        }

        public string? Describe(string pipeline) => "merging with nobody";

        private sealed class Membership(Group group) : MergeMembership
        {
            public override string Replica => "me";

            public override StateOwners Owners { get; } = StateOwners.Alone("me");

            public override HybridClock Clock { get; } = new();

            public override void Dispose() => Interlocked.Decrement(ref group.Merging);
        }
    }

    private async Task<TestRun.Live> Begin(string text, IMergeGroup? group)
    {
        var live = TestRun.BeginLive(text, state: new StateSettings { Folder = Path.Combine(_temp.Path, "p"), Sync = false }, mergeGroup: group);
        await Wait.Until(() => live.Run.At("Sink").Count > 0);
        return live;
    }

    private static string Warnings(Meep2.Meeplang.Editing.LiveChange change) => string.Join("\n", change.Diagnostics);

    [Test]
    public async Task Adding_merge_on_to_a_running_pipeline_says_that_it_waits_for_a_restart()
    {
        await using var live = await Begin(Alone, _group);
        var change = await live.Pipeline.ChangeAsync(Merged);

        await Assert.That(change.Applied).IsTrue();
        await Assert.That(Warnings(change)).Contains("(2,5)").And.Contains("It starts merging with the group's other members when it's next started");
        await Assert.That(live.Run.Notices).Contains(n => n.Contains("starts merging", StringComparison.Ordinal));
        await Assert.That(_group.Merging).IsEqualTo(0);
        await Assert.That(live.Pipeline.Pipeline.MergeNote).IsNull().Because("it doesn't merge yet, whatever its text says");

        // Once is enough, and putting it back needs nothing said.
        await Assert.That(Warnings(await live.Pipeline.ChangeAsync(Merged + "\n    Sink"))).IsEqualTo("");
        await Assert.That(Warnings(await live.Pipeline.ChangeAsync(Alone))).IsEqualTo("");
    }

    [Test]
    public async Task Taking_merge_on_out_of_a_running_pipeline_says_that_it_goes_on_merging_until_a_restart()
    {
        await using var live = await Begin(Merged, _group);
        await Assert.That(_group.Merging).IsEqualTo(1);
        var change = await live.Pipeline.ChangeAsync(Alone);

        await Assert.That(Warnings(change)).Contains("It goes on merging with the group's other members until it's stopped and started again");
        await Assert.That(live.Run.Notices).Contains(n => n.Contains("goes on merging", StringComparison.Ordinal));
        await Assert.That(_group.Merging).IsEqualTo(1);
        await Assert.That(live.Pipeline.Pipeline.MergeNote).IsEqualTo("merging with nobody").Because("it still does, whatever its text says");
        await Assert.That(Warnings(await live.Pipeline.ChangeAsync(Merged))).IsEqualTo("");
    }

    [Test]
    public async Task Without_a_group_a_change_to_merge_on_changes_nothing_so_nothing_is_said()
    {
        await using var live = await Begin(Alone, group: null);
        await Assert.That(Warnings(await live.Pipeline.ChangeAsync(Merged))).IsEqualTo("");
    }
}
