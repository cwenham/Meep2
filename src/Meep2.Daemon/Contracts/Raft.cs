namespace Meep2.Daemon;

/// <summary>The Raft group this daemon is in, as <c>meep raft status</c> shows it (raft.md, "The command line and the daemon").</summary>
/// <param name="Daemon">This daemon's ID, which is its member ID.</param>
/// <param name="InGroup">Whether it's in a group.</param>
public sealed record RaftStatus(string Daemon, bool InGroup)
{
    /// <summary>The group's ID.</summary>
    public string? Group { get; init; }

    /// <summary>This member's role in Raft now: follower, pre-candidate, candidate or leader.</summary>
    public string? State { get; init; }

    /// <summary>The term it's in.</summary>
    public long Term { get; init; }

    /// <summary>The member it takes to lead, if it knows of one.</summary>
    public string? Leader { get; init; }

    /// <summary>The last entry it knows to be committed.</summary>
    public long Commit { get; init; }

    /// <summary>The last entry it has applied.</summary>
    public long Applied { get; init; }

    /// <summary>The last entry in its log.</summary>
    public long LastIndex { get; init; }

    /// <summary>The last entry its snapshot covers.</summary>
    public long SnapshotIndex { get; init; }

    /// <summary>The heartbeat, in milliseconds.</summary>
    public int HeartbeatMs { get; init; }

    /// <summary>The election timeout, in milliseconds, before it's randomised up to twice as long.</summary>
    public int ElectionMs { get; init; }

    /// <summary>The members.</summary>
    public IReadOnlyList<RaftMemberStatus> Members { get; init; } = [];

    /// <summary>How many times its log has been synced since the daemon started.</summary>
    public long Syncs { get; init; }

    /// <summary>The average time a save took, sync included, in milliseconds.</summary>
    public double? SaveMs { get; init; }

    /// <summary>How many moves of state machines this daemon asked the leader to make since it started (change-check.md, Q558).</summary>
    public long MovesAsked { get; init; }

    /// <summary>How many moves this daemon made for other members that asked it, as their leader, since it started.</summary>
    public long MovesForOthers { get; init; }

    /// <summary>Why Raft isn't running here, such as a damaged log.</summary>
    public string? Problem { get; init; }

    /// <summary>The standby pipelines this daemon has: those it runs, and those it follows (standby.md, Q582).</summary>
    public IReadOnlyList<StandbyStatus> Standby { get; init; } = [];

    /// <summary>The merged pipelines running here, and whom each merges with (merging.md, Q601).</summary>
    public IReadOnlyList<MergeStatus> Merging { get; init; } = [];
}

/// <summary>One member of the group.</summary>
/// <param name="Id">Its daemon's ID.</param>
/// <param name="Role">voter, witness or learner.</param>
/// <param name="Address">Where it's reached, as in meep://strawberry.local:7380/@raft.</param>
public sealed record RaftMemberStatus(string Id, string Role, string Address)
{
    /// <summary>The key ID its peer identity proves itself with.</summary>
    public string? Key { get; init; }

    /// <summary>Whether it's this daemon.</summary>
    public bool Self { get; init; }

    /// <summary>Whether it leads.</summary>
    public bool Leader { get; init; }

    /// <summary>On the leader: how far its log is known to match the leader's.</summary>
    public long? Match { get; init; }

    /// <summary>On the leader: probe, replicate or snapshot.</summary>
    public string? Progress { get; init; }

    /// <summary>Whether this daemon's connection to it is open.</summary>
    public bool? Connected { get; init; }

    /// <summary>How far its clock is ahead of this one's, in milliseconds, give or take half the round trip.</summary>
    public double? OffsetMs { get; init; }

    /// <summary>The shortest round trip to it in the last minute, in milliseconds.</summary>
    public double? RoundTripMs { get; init; }

    /// <summary>How unlikely its silence is, as phi-accrual measures it.</summary>
    public double? Phi { get; init; }

    /// <summary>Whether phi has passed 8: it's only reported, and starts nothing (Q526).</summary>
    public bool Suspect { get; init; }

    /// <summary>The last problem connecting to it, if the connection isn't open.</summary>
    public string? Problem { get; init; }
}

/// <summary>What <c>meep raft init</c> sends.</summary>
/// <param name="Address">Where other daemons reach this one, or null for the daemon's listen address.</param>
/// <param name="HeartbeatMs">The heartbeat, in milliseconds, or null for 200.</param>
/// <param name="ElectionMs">The election timeout, in milliseconds, or null for 2000.</param>
public sealed record RaftInitRequest(string? Address, int? HeartbeatMs, int? ElectionMs);

/// <summary>What <c>meep raft add</c> sends.</summary>
/// <param name="Address">The daemon to add, as a host, host:port, or meep:// address.</param>
/// <param name="Witness">Whether it's to be a witness rather than a voter.</param>
public sealed record RaftAddRequest(string Address, bool Witness);

/// <summary>What <c>meep raft lead</c> sends.</summary>
/// <param name="Member">The voter to hand leadership to, by its ID or the start of it.</param>
public sealed record RaftLeadRequest(string Member);

/// <summary>What changing the group did, step by step, and the group after.</summary>
/// <param name="Steps">Each step, as it happened.</param>
/// <param name="Status">The group after.</param>
public sealed record RaftChange(IReadOnlyList<string> Steps, RaftStatus Status);

/// <summary>What <c>meep raft note</c> sends.</summary>
/// <param name="Text">The note.</param>
public sealed record RaftNoteRequest(string Text);

/// <summary>A note, as the group's log holds it.</summary>
/// <param name="Index">Its entry's index.</param>
/// <param name="From">The daemon it was written on.</param>
/// <param name="At">When, by that daemon's clock, in UTC.</param>
/// <param name="Text">What it says.</param>
public sealed record RaftNote(long Index, string From, DateTime At, string Text);

/// <summary>The notes, as of an index every member has committed.</summary>
/// <param name="Notes">The last notes, oldest first.</param>
/// <param name="Index">The index they're read as of.</param>
public sealed record RaftNotes(IReadOnlyList<RaftNote> Notes, long Index);

/// <summary>A standby pipeline, as <c>meep raft status</c> and <c>meep state show</c> report it (Q582).</summary>
/// <param name="Pipeline">The pipeline.</param>
/// <param name="State">active (it runs here), following, or waiting.</param>
public sealed record StandbyStatus(string Pipeline, string State)
{
    /// <summary>While active: the term it runs in.</summary>
    public long? Term { get; init; }

    /// <summary>The epoch of the last frame written here (active) or applied here (following).</summary>
    public long? Epoch { get; init; }

    /// <summary>The sequence number of that frame.</summary>
    public long? Sequence { get; init; }

    /// <summary>While following: the member it follows, by its host.</summary>
    public string? Leader { get; init; }

    /// <summary>While not active: what it's doing, for people.</summary>
    public string? Note { get; init; }

    /// <summary>While active: its followers.</summary>
    public IReadOnlyList<StandbyFollowerStatus> Followers { get; init; } = [];
}

/// <summary>A member following a standby pipeline that runs here.</summary>
/// <param name="Member">The member's ID.</param>
/// <param name="Name">The member, by its host.</param>
public sealed record StandbyFollowerStatus(string Member, string Name)
{
    /// <summary>The epoch of the last frame it acknowledged.</summary>
    public long Epoch { get; init; }

    /// <summary>The sequence number of that frame.</summary>
    public long Sequence { get; init; }

    /// <summary>How many frames it's behind, when it's in the same epoch.</summary>
    public long? Behind { get; init; }

    /// <summary>How long ago it last acknowledged, in milliseconds.</summary>
    public long AckedMsAgo { get; init; }
}

/// <summary>A merged pipeline running here, as <c>meep raft status</c> reports it (merging.md, Q601).</summary>
/// <param name="Pipeline">The pipeline.</param>
public sealed record MergeStatus(string Pipeline)
{
    /// <summary>Whom it merges with, for people.</summary>
    public string? Note { get; init; }

    /// <summary>How many members are pulling its state from this daemon now.</summary>
    public int Serving { get; init; }

    /// <summary>The members it pulls from.</summary>
    public IReadOnlyList<MergePeerStatus> Peers { get; init; } = [];
}

/// <summary>A member a merged pipeline pulls state from.</summary>
/// <param name="Member">The member's ID.</param>
/// <param name="Name">The member, by its host.</param>
public sealed record MergePeerStatus(string Member, string Name)
{
    /// <summary>Whether it's connected and has taken the member's whole state.</summary>
    public bool Connected { get; init; }

    /// <summary>How long ago the member was last heard from, in milliseconds.</summary>
    public long? HeardMsAgo { get; init; }

    /// <summary>How many of its entries have been merged here since the daemon started.</summary>
    public long Merged { get; init; }

    /// <summary>Why it isn't merging, for people.</summary>
    public string? Problem { get; init; }

    /// <summary>Whether it owns keys: it's a voter (Q592, Q602).</summary>
    public bool Owner { get; init; }
}
