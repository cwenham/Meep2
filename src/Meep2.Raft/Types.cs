namespace Meep2.Raft;

/// <summary>What a member of a group does (raft.md, "Roles").</summary>
public enum MemberRole : byte
{
    /// <summary>Votes, keeps the log, and can lead.</summary>
    Voter = 0,

    /// <summary>Votes and keeps the log, and leads only to hand leadership to a voter. Never the active daemon.</summary>
    Witness = 1,

    /// <summary>Keeps the log without voting: a daemon catching up before it's made a voter or witness.</summary>
    Learner = 2,
}

/// <summary>A member of a group.</summary>
/// <param name="Id">Its daemon's ID.</param>
/// <param name="Role">What it does.</param>
/// <param name="Address">The meep:// address its <c>@raft</c> inbox is reached at, as <c>meep://strawberry.local:7380</c>.</param>
/// <param name="Key">The key ID its peer identity proves itself with (Q513).</param>
/// <param name="Becomes">
/// For a learner added to become a voter or witness: that role, which the leader gives it once it has caught up (Q520).
/// </param>
public sealed record Member(string Id, MemberRole Role, string Address = "", string Key = "", MemberRole? Becomes = null)
{
    /// <summary>Whether it votes: a voter or a witness.</summary>
    public bool Votes => Role is MemberRole.Voter or MemberRole.Witness;
}

/// <summary>A group's timings, kept in its configuration so every member agrees on them (Q518).</summary>
/// <param name="HeartbeatMs">How often the leader sends heartbeats.</param>
/// <param name="ElectionMs">How long a follower waits without hearing from a leader before it starts an election; it waits a random time between this and twice this.</param>
/// <param name="Lease">Whether the leader serves reads on its lease, without a round of heartbeats (Q521).</param>
public sealed record GroupTiming(int HeartbeatMs = 200, int ElectionMs = 2000, bool Lease = false)
{
    /// <summary>The defaults: a heartbeat every 200 ms, an election after 2 to 4 s, no lease.</summary>
    public static GroupTiming Default { get; } = new();
}

/// <summary>A group's members and timings, as of an index of its log.</summary>
public sealed record Configuration
{
    /// <summary>Makes a configuration.</summary>
    public Configuration(IEnumerable<Member> members, GroupTiming? timing = null)
    {
        ArgumentNullException.ThrowIfNull(members);
        Members = [.. members.OrderBy(m => m.Id, StringComparer.Ordinal)];
        if (Members.Select(m => m.Id).Distinct(StringComparer.Ordinal).Count() != Members.Count)
            throw new ArgumentException("A member is listed twice.", nameof(members));
        Timing = timing ?? GroupTiming.Default;
    }

    /// <summary>No members: a daemon that has been invited, before it has heard the group's configuration.</summary>
    public static Configuration Empty { get; } = new([]);

    /// <summary>The members, in order of ID.</summary>
    public IReadOnlyList<Member> Members { get; }

    /// <summary>The timings.</summary>
    public GroupTiming Timing { get; init; }

    /// <summary>The member with this ID, or null.</summary>
    public Member? Find(string id) => Members.FirstOrDefault(m => m.Id == id);

    /// <summary>Whether a daemon is a member, in any role.</summary>
    public bool Contains(string id) => Find(id) is not null;

    /// <summary>The members that vote.</summary>
    public IEnumerable<Member> Voters => Members.Where(m => m.Votes);

    /// <summary>How many votes make a majority.</summary>
    public int Quorum => Voters.Count() / 2 + 1;

    /// <summary>A copy with a member added, or changed if it's there.</summary>
    public Configuration With(Member member)
    {
        ArgumentNullException.ThrowIfNull(member);
        return new Configuration(Members.Where(m => m.Id != member.Id).Append(member), Timing);
    }

    /// <summary>A copy without a member.</summary>
    public Configuration Without(string id) => new(Members.Where(m => m.Id != id), Timing);

    /// <summary>How many voters are in one and not the other: one change at a time means at most one (raft.md, "Membership").</summary>
    public int VotersChangedFrom(Configuration other)
    {
        ArgumentNullException.ThrowIfNull(other);
        var mine = Voters.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
        var theirs = other.Voters.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
        mine.SymmetricExceptWith(theirs);
        return mine.Count;
    }

    /// <summary>Whether two configurations list the same members and timings.</summary>
    public bool Same(Configuration? other) =>
        other is not null && Timing == other.Timing && Members.SequenceEqual(other.Members);

    /// <inheritdoc/>
    public override string ToString() =>
        string.Join(", ", Members.Select(m => m.Role == MemberRole.Voter ? m.Id : $"{m.Id} ({m.Role.ToString().ToLowerInvariant()})"));
}

/// <summary>What an entry of the log is.</summary>
public enum EntryKind : byte
{
    /// <summary>Nothing: the entry a new leader adds to commit something of its own term.</summary>
    NoOp = 0,

    /// <summary>A new configuration, in <see cref="Entry.Configuration"/>.</summary>
    Configuration = 1,

    /// <summary>A command for the state machine, under <see cref="Entry.Topic"/>.</summary>
    Command = 2,
}

/// <summary>
/// Which client proposed a command, so a retry isn't applied twice (thesis §6.3).
/// </summary>
/// <param name="Client">The client's ID, new for each daemon process.</param>
/// <param name="Serial">The command's number, from 1, one more for each of the client's commands.</param>
/// <param name="Acked">The highest serial below which the client has had every result, so older results can be forgotten.</param>
public readonly record struct ClientStamp(Guid Client, long Serial, long Acked);

/// <summary>An entry of the log.</summary>
/// <param name="Term">The term of the leader that added it.</param>
/// <param name="Index">Its place in the log, from 1.</param>
/// <param name="Kind">What it is.</param>
public sealed record Entry(long Term, long Index, EntryKind Kind)
{
    /// <summary>A command's topic, as <c>change</c> or <c>note</c>, which says who applies it.</summary>
    public string Topic { get; init; } = "";

    /// <summary>A command's bytes.</summary>
    public ReadOnlyMemory<byte> Data { get; init; }

    /// <summary>Who proposed a command, if it's to be applied once however often it's sent.</summary>
    public ClientStamp? Client { get; init; }

    /// <summary>A configuration entry's configuration.</summary>
    public Configuration? Configuration { get; init; }

    /// <summary>About how many bytes it takes, to keep messages and logs within limits.</summary>
    public int Size => 24 + Data.Length + Topic.Length + (Configuration?.Members.Sum(m => 16 + m.Id.Length + m.Address.Length + m.Key.Length) ?? 0);

    /// <summary>A command.</summary>
    public static Entry Command(string topic, ReadOnlyMemory<byte> data, ClientStamp? client = null) =>
        new(0, 0, EntryKind.Command) { Topic = topic, Data = data, Client = client };

    /// <inheritdoc/>
    public override string ToString() => Kind switch
    {
        EntryKind.NoOp => $"{Index}@{Term} no-op",
        EntryKind.Configuration => $"{Index}@{Term} members {Configuration}",
        _ => $"{Index}@{Term} {Topic} ({Data.Length} bytes)",
    };
}

/// <summary>What a member must have on disk before it sends anything: its term, its vote, and how far it knows the log is committed.</summary>
/// <param name="Term">The latest term it has seen.</param>
/// <param name="Vote">Whom it voted for in that term, or null.</param>
/// <param name="Commit">The highest index it knows is committed.</param>
public readonly record struct HardState(long Term, string? Vote, long Commit);

/// <summary>What a snapshot covers.</summary>
/// <param name="Index">The last index it includes.</param>
/// <param name="Term">That entry's term.</param>
/// <param name="Configuration">The configuration as of that index.</param>
public sealed record SnapshotMeta(long Index, long Term, Configuration Configuration);

/// <summary>A snapshot: the state machine as of an index, with what it covers.</summary>
/// <param name="Meta">What it covers.</param>
/// <param name="Data">The state machine's bytes.</param>
public sealed record Snapshot(SnapshotMeta Meta, ReadOnlyMemory<byte> Data);

/// <summary>What a member is doing now.</summary>
public enum RaftRole : byte
{
    /// <summary>Following a leader, or waiting to hear from one.</summary>
    Follower,

    /// <summary>Asking whether it would win an election, without raising its term (PreVote).</summary>
    PreCandidate,

    /// <summary>Asking for votes in a term of its own.</summary>
    Candidate,

    /// <summary>Leading.</summary>
    Leader,
}

/// <summary>Who leads, in which term, and what this member is doing: what changes without being saved.</summary>
/// <param name="Leader">The leader's ID, if this member knows it.</param>
/// <param name="Role">What this member is doing.</param>
/// <param name="Term">The term.</param>
public readonly record struct SoftState(string? Leader, RaftRole Role, long Term);

/// <summary>A read that may go ahead once the state machine has applied <see cref="Index"/>; or, if it's negative, one that has failed and should be tried again.</summary>
/// <param name="RequestId">The ID the read was asked with.</param>
/// <param name="Index">The index to wait for, or -1 if the read failed (this member stopped leading, say).</param>
public readonly record struct ReadState(long RequestId, long Index)
{
    /// <summary>Whether the read failed.</summary>
    public bool Failed => Index < 0;
}

/// <summary>What happened to a proposal.</summary>
public enum ProposeOutcome
{
    /// <summary>This member leads, and added it to its log at <see cref="Proposed.Index"/>.</summary>
    Appended,

    /// <summary>It was sent to the leader, which will add it if it's still leading.</summary>
    Forwarded,

    /// <summary>No leader is known: try again later.</summary>
    NoLeader,

    /// <summary>It was refused, for <see cref="Proposed.Why"/>.</summary>
    Refused,
}

/// <summary>What happened to a proposal.</summary>
/// <param name="Outcome">What happened.</param>
/// <param name="Index">Where it was added, when it was.</param>
/// <param name="Term">The term it was added in.</param>
/// <param name="Leader">The leader, if known.</param>
/// <param name="Why">Why it was refused.</param>
public readonly record struct Proposed(ProposeOutcome Outcome, long Index = 0, long Term = 0, string? Leader = null, string? Why = null);
