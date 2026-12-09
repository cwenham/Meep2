namespace Meep2.Raft;

/// <summary>What a message between members is.</summary>
public enum MessageKind : byte
{
    /// <summary>Would you vote for me in <see cref="RaftMessage.Term"/>? Its <see cref="RaftMessage.Index"/> and <see cref="RaftMessage.LogTerm"/> are the asker's last entry.</summary>
    PreVote = 1,

    /// <summary>The answer to a <see cref="PreVote"/>.</summary>
    PreVoteResponse = 2,

    /// <summary>Vote for me in <see cref="RaftMessage.Term"/>. Its <see cref="RaftMessage.Index"/> and <see cref="RaftMessage.LogTerm"/> are the asker's last entry.</summary>
    Vote = 3,

    /// <summary>The answer to a <see cref="Vote"/>.</summary>
    VoteResponse = 4,

    /// <summary>Entries after <see cref="RaftMessage.Index"/>, whose term is <see cref="RaftMessage.LogTerm"/>.</summary>
    Append = 5,

    /// <summary>
    /// The answer to an <see cref="Append"/>: on success, <see cref="RaftMessage.Index"/> is the follower's last index
    /// that matches; refused, it's the index refused, with a hint where to try next.
    /// </summary>
    AppendResponse = 6,

    /// <summary>I'm still leading. Carries how far the follower may commit, and a number to echo for reads.</summary>
    Heartbeat = 7,

    /// <summary>The answer to a <see cref="Heartbeat"/>, echoing its <see cref="RaftMessage.Context"/>.</summary>
    HeartbeatResponse = 8,

    /// <summary>A piece of a snapshot (InstallSnapshot).</summary>
    Snapshot = 9,

    /// <summary>The answer to a piece of a snapshot: <see cref="RaftMessage.Hint"/> is how many bytes the follower has, in order.</summary>
    SnapshotResponse = 10,

    /// <summary>Start an election now: the leader is handing leadership to you.</summary>
    TimeoutNow = 11,

    /// <summary>A proposal, sent on from a follower to the leader.</summary>
    Propose = 12,

    /// <summary>A read, sent on from a follower to the leader, with its request ID in <see cref="RaftMessage.Context"/>.</summary>
    ReadIndex = 13,

    /// <summary>The leader's answer to a <see cref="ReadIndex"/>: the index the read must wait for.</summary>
    ReadIndexResponse = 14,
}

/// <summary>A message between members of a group, as etcd's <c>raftpb.Message</c>: one shape for every kind, each using the fields it needs.</summary>
/// <param name="Kind">What it is.</param>
/// <param name="From">The member it's from.</param>
/// <param name="To">The member it's for.</param>
/// <param name="Term">The sender's term, or the term it asks for votes in.</param>
public sealed record RaftMessage(MessageKind Kind, string From, string To, long Term)
{
    /// <summary>An index: what it is depends on <see cref="Kind"/>.</summary>
    public long Index { get; init; }

    /// <summary>The term of the entry at <see cref="Index"/>.</summary>
    public long LogTerm { get; init; }

    /// <summary>The leader's commit index.</summary>
    public long Commit { get; init; }

    /// <summary>Entries, for <see cref="MessageKind.Append"/> and <see cref="MessageKind.Propose"/>.</summary>
    public IReadOnlyList<Entry> Entries { get; init; } = [];

    /// <summary>Whether a vote, an append or a snapshot is refused.</summary>
    public bool Reject { get; init; }

    /// <summary>A refused append's hint of the follower's last index that may match; a snapshot's bytes received.</summary>
    public long Hint { get; init; }

    /// <summary>The term at <see cref="Hint"/>.</summary>
    public long HintTerm { get; init; }

    /// <summary>Whether a vote is asked for because the leader handed leadership on, so a follower's lease doesn't stop it.</summary>
    public bool Transfer { get; init; }

    /// <summary>A heartbeat's number, echoed, or a read's request ID.</summary>
    public long Context { get; init; }

    /// <summary>A piece of a snapshot.</summary>
    public SnapshotChunk? Chunk { get; init; }

    /// <inheritdoc/>
    public override string ToString() =>
        $"{Kind} {From}→{To} t{Term} i{Index} lt{LogTerm} c{Commit} n{Entries.Count}{(Reject ? " reject" : "")}{(Transfer ? " transfer" : "")} h{Hint}/{HintTerm} x{Context}{(Chunk is { } c ? $" chunk {c.Offset}+{c.Data.Length}/{c.Total} of {c.Meta.Index}@{c.Meta.Term}" : "")}";
}

/// <summary>A piece of a snapshot, as InstallSnapshot sends it.</summary>
/// <param name="Meta">What the whole snapshot covers.</param>
/// <param name="Offset">Where this piece starts.</param>
/// <param name="Total">How many bytes the whole snapshot has.</param>
/// <param name="Data">This piece's bytes.</param>
public sealed record SnapshotChunk(SnapshotMeta Meta, long Offset, long Total, ReadOnlyMemory<byte> Data)
{
    /// <summary>Whether it's the last piece.</summary>
    public bool Last => Offset + Data.Length >= Total;
}

/// <summary>
/// What a node has for its host to do, in this order (raft.md, "A pure state machine"): save <see cref="HardState"/>,
/// <see cref="Entries"/> and <see cref="Snapshot"/>, syncing if <see cref="MustSync"/>; then send
/// <see cref="Messages"/>; then apply <see cref="Committed"/>; then answer <see cref="Reads"/> as their indexes are
/// applied. Then <see cref="RaftNode.Advance"/>.
/// </summary>
public sealed class Ready
{
    /// <summary>The term, vote and commit index, if they changed.</summary>
    public HardState? HardState { get; init; }

    /// <summary>Whether what's saved must be synced before the messages go: true when the term, the vote or the entries changed.</summary>
    public bool MustSync { get; init; }

    /// <summary>Entries to save, replacing any the log has from the first one's index on.</summary>
    public IReadOnlyList<Entry> Entries { get; init; } = [];

    /// <summary>A snapshot from the leader, to save and restore the state machine from, before <see cref="Committed"/>.</summary>
    public Snapshot? Snapshot { get; init; }

    /// <summary>Messages to send, once the above are saved.</summary>
    public IReadOnlyList<RaftMessage> Messages { get; init; } = [];

    /// <summary>Entries now committed, to apply in order.</summary>
    public IReadOnlyList<Entry> Committed { get; init; } = [];

    /// <summary>Reads that may go ahead once their index is applied, or have failed.</summary>
    public IReadOnlyList<ReadState> Reads { get; init; } = [];

    /// <summary>Who leads and what this member is doing, if that changed.</summary>
    public SoftState? Soft { get; init; }

    /// <summary>Whether there's nothing to do.</summary>
    public bool IsEmpty =>
        HardState is null && Entries.Count == 0 && Snapshot is null && Messages.Count == 0 && Committed.Count == 0 && Reads.Count == 0 && Soft is null;
}

/// <summary>What a node starts from: what its host had on disk.</summary>
/// <param name="HardState">The term, vote and commit index.</param>
/// <param name="Snapshot">The latest snapshot, whose data the node keeps to send to followers that need it.</param>
/// <param name="Entries">The entries after the snapshot, in order.</param>
public sealed record RaftStart(HardState HardState, Snapshot Snapshot, IReadOnlyList<Entry> Entries)
{
    /// <summary>A new group's first member, or one invited to join: nothing in the log, and a configuration at index 0.</summary>
    public static RaftStart New(Configuration configuration) =>
        new(default, new Snapshot(new SnapshotMeta(0, 0, configuration), ReadOnlyMemory<byte>.Empty), []);
}
