namespace Meep2.Raft;

/// <summary>How a node behaves, apart from the group's timings, which are in its configuration.</summary>
public sealed record RaftOptions
{
    /// <summary>This member's ID.</summary>
    public required string Id { get; init; }

    /// <summary>The source of the node's only randomness, its election timeouts: seeded in the simulation, so a run can be repeated.</summary>
    public required Random Random { get; init; }

    /// <summary>How long a tick is, in milliseconds, to turn the group's timings into ticks. The host ticks the node this often.</summary>
    public int TickMs { get; init; } = 50;

    /// <summary>Whether a member asks whether it would win before it raises its term (thesis §9.6).</summary>
    public bool PreVote { get; init; } = true;

    /// <summary>Whether a leader that hasn't heard from a majority within an election timeout steps down, and followers that have heard from one ignore requests for votes.</summary>
    public bool CheckQuorum { get; init; } = true;

    /// <summary>About the most bytes of entries in one append.</summary>
    public int MaxAppendBytes { get; init; } = 1024 * 1024;

    /// <summary>How many appends may be waiting for their answers to one follower.</summary>
    public int Window { get; init; } = 64;

    /// <summary>How big each piece of a snapshot is (raft.md, "Snapshots in pieces").</summary>
    public int SnapshotChunkBytes { get; init; } = 256 * 1024;

    /// <summary>The biggest snapshot a follower takes, against a leader that claims one that would fill memory.</summary>
    public long MaxSnapshotBytes { get; init; } = 512L * 1024 * 1024;

    /// <summary>
    /// Only for tests of the simulation itself: leaves out the rule that a new leader commits an entry of its own term
    /// before changing the membership, to show the simulation catches what goes wrong without it.
    /// </summary>
    internal bool UnsafeSkipNoOpRule { get; init; }
}
