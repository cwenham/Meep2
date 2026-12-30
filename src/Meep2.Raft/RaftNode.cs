namespace Meep2.Raft;

/// <summary>
/// One member of a Raft group, as a pure state machine, as etcd's <c>raft</c> is (raft.md, "A pure state machine"):
/// no threads, sockets, disk or clock. Ticks (<see cref="Tick"/>), messages (<see cref="Step"/>) and requests
/// (<see cref="Propose"/>, <see cref="ChangeMembers"/>, <see cref="Read"/>, <see cref="TransferTo"/>) go in; a
/// <see cref="Ready"/> comes out, for the host to save, send and apply, in that order, before
/// <see cref="Advance"/>. Not safe to use from more than one thread at once.
/// </summary>
/// <remarks>
/// Follows the extended paper and Ongaro's thesis: PreVote and CheckQuorum (§9.6), one membership change at a time
/// (§4.1) with the no-op rule found after it, a learner role, a witness that leads only to hand leadership on, leadership
/// transfer (§3.10), ReadIndex and the leader's lease (§6.4), and snapshots sent in pieces (§5).
/// </remarks>
public sealed class RaftNode
{
    private readonly RaftOptions _options;
    private readonly RaftLog _log;
    private readonly Dictionary<string, Progress> _progress = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _votes = new(StringComparer.Ordinal);
    private readonly List<RaftMessage> _messages = [];
    private readonly List<ReadState> _readStates = [];
    private readonly List<PendingRead> _reads = [];
    private readonly List<(string From, long Id)> _readsBeforeCommit = [];
    private readonly Dictionary<long, long> _heartbeatSentAt = [];

    // Members a configuration has taken out, and the ticks left to keep sending to them once that's committed, so they
    // learn they were removed. They count for nothing: not votes, commits, reads or leases.
    private readonly Dictionary<string, int> _departing = new(StringComparer.Ordinal);

    private HardState _savedHard;
    private SoftState _reportedSoft;
    private long _readyLast = -1;
    private long _readyLastTerm;
    private long _readyApplied;
    private bool _readyTaken;

    // Ticks.
    private long _now;
    private int _electionElapsed;
    private int _heartbeatElapsed;
    private int _randomizedTimeout;
    private int _heartbeatTicks;
    private int _electionTicks;

    // A member that has just started hasn't the memory of a lease it may have given: it refuses votes for an election
    // timeout, as though it had heard from a leader (Q521).
    private bool _startGuard = true;

    private long _noOpIndex;
    private long _pendingConfigurationIndex;
    private long _heartbeatSeq;
    private string? _transferee;
    private int _transferElapsed;
    private bool _leaseBroken;

    // A snapshot arriving in pieces.
    private Incoming? _incoming;

    /// <summary>Starts a node from what its host had on disk.</summary>
    public RaftNode(RaftOptions options, RaftStart start)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(start);
        _options = options;
        _log = new RaftLog(start.Snapshot, start.Entries, start.HardState.Commit);
        Term = start.HardState.Term;
        Vote = start.HardState.Vote;
        _savedHard = new HardState(Term, Vote, _log.Committed);
        (Configuration, ConfigurationIndex) = _log.ConfigurationAt(_log.Last);
        SetTimings();
        _reportedSoft = Soft;
        ResetElectionTimer();
    }

    /// <summary>This member's ID.</summary>
    public string Id => _options.Id;

    /// <summary>The latest term this member has seen.</summary>
    public long Term { get; private set; }

    /// <summary>Whom it voted for in <see cref="Term"/>.</summary>
    public string? Vote { get; private set; }

    /// <summary>The leader, if known.</summary>
    public string? Leader { get; private set; }

    /// <summary>What this member is doing.</summary>
    public RaftRole Role { get; private set; }

    /// <summary>The latest configuration in the log, committed or not: it takes effect when it's added (§4.1).</summary>
    public Configuration Configuration { get; private set; }

    /// <summary>The index of <see cref="Configuration"/>'s entry, or of the snapshot it came from.</summary>
    public long ConfigurationIndex { get; private set; }

    /// <summary>The log's last index.</summary>
    public long LastIndex => _log.Last;

    /// <summary>The log's last entry's term.</summary>
    public long LastTerm => _log.LastTerm;

    /// <summary>The log's first index still held, after the snapshot.</summary>
    public long FirstIndex => _log.First;

    /// <summary>The highest index known to be committed.</summary>
    public long Committed => _log.Committed;

    /// <summary>The highest index handed out to apply.</summary>
    public long Applied => _log.Applied;

    /// <summary>
    /// The highest index the host has saved. Entries after it came since the last <see cref="Ready"/> was taken, and
    /// are in the next.
    /// </summary>
    public long Saved => _log.Stable;

    /// <summary>The latest snapshot's index.</summary>
    public long SnapshotIndex => _log.Snapshot.Meta.Index;

    /// <summary>Who leads and what this member is doing.</summary>
    public SoftState Soft => new(Leader, Role, Term);

    /// <summary>The heartbeat interval, in ticks, as the configuration has it.</summary>
    public int HeartbeatTicks => _heartbeatTicks;

    /// <summary>The election timeout, in ticks, as the configuration has it.</summary>
    public int ElectionTicks => _electionTicks;

    /// <summary>Whether this member may start an election: it votes in the latest configuration.</summary>
    public bool Promotable => Configuration.Find(Id) is { Votes: true };

    /// <summary>Whether this member leads and has committed an entry of its own term, so it knows what's committed (§6.4).</summary>
    public bool CommittedInTerm => Role == RaftRole.Leader && _log.Committed >= _noOpIndex;

    /// <summary>How many reads this node has answered on its lease, for tests.</summary>
    internal long LeaseReads { get; private set; }

    /// <summary>The term of an entry, or null if the log doesn't have it.</summary>
    public long? TermAt(long index) => _log.TermAt(index);

    /// <summary>The entries held between two indexes, for tests and status.</summary>
    public IReadOnlyList<Entry> Entries(long from, long through) => _log.Slice(from, through, int.MaxValue);

    /// <summary>What the leader knows of each other member: its match index and how it's being sent the log.</summary>
    public IReadOnlyDictionary<string, (long Match, long Next, string State, bool Active)> Followers =>
        _progress.ToDictionary(p => p.Key, p => (p.Value.Match, p.Value.Next, p.Value.State.ToString().ToLowerInvariant(), p.Value.RecentActive), StringComparer.Ordinal);

    // ───── The ways in ─────

    /// <summary>One tick of the host's clock.</summary>
    public void Tick()
    {
        _now++;
        if (Role == RaftRole.Leader)
            TickLeader();
        else
            TickElection();
    }

    /// <summary>A message from another member.</summary>
    public void Step(RaftMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.To != Id || message.From == Id)
            return;
        // Messages from daemons that aren't members are dropped, which keeps a removed member that doesn't know it from
        // disturbing the group. A member that isn't in its own configuration, as one just invited is, hears anyone.
        // Its own leader is heard even so: a leader removing itself leads until the change commits, then hands over. So
        // are a departing member's answers to what the leader still sends it, so it learns it was removed. And so is
        // any leader of this member's term or a later one: there is one leader a term, so it speaks for the group, and
        // this member may simply not know its configuration yet, having been away while the leader joined. Dropping it
        // would leave this member out for good, never hearing the configuration that names the leader.
        if (Configuration.Contains(Id) && !Configuration.Contains(message.From) && message.From != Leader
            && !(_departing.ContainsKey(message.From) && message.Kind is MessageKind.AppendResponse or MessageKind.HeartbeatResponse or MessageKind.SnapshotResponse)
            && !(message.Term >= Term && message.Kind is MessageKind.Append or MessageKind.Heartbeat or MessageKind.Snapshot))
        {
            return;
        }

        if (message.Term > Term)
        {
            if (message.Kind is MessageKind.PreVote or MessageKind.Vote && !message.Transfer && InLease)
                return; // §4.2.3 and CheckQuorum: a member hearing from its leader ignores elections
            switch (message.Kind)
            {
                case MessageKind.PreVote:
                    break; // a PreVote doesn't change the term
                case MessageKind.PreVoteResponse when !message.Reject:
                    break; // granted for the term we'd raise to
                default:
                    var leader = message.Kind is MessageKind.Append or MessageKind.Heartbeat or MessageKind.Snapshot ? message.From : null;
                    BecomeFollower(message.Term, leader);
                    break;
            }
        }
        else if (message.Term < Term)
        {
            if (message.Kind is MessageKind.Append or MessageKind.Heartbeat && (_options.CheckQuorum || _options.PreVote))
            {
                // An old leader, or this member's term rose while it was cut off: answering with this term tells the
                // old leader to step down, so the group can move on to this term (as etcd does).
                Send(new RaftMessage(MessageKind.AppendResponse, Id, message.From, Term));
            }
            else if (message.Kind == MessageKind.PreVote)
            {
                Send(new RaftMessage(MessageKind.PreVoteResponse, Id, message.From, Term) { Reject = true });
            }
            return;
        }

        switch (message.Kind)
        {
            case MessageKind.PreVote or MessageKind.Vote:
                StepVote(message);
                return;
        }
        switch (Role)
        {
            case RaftRole.Leader:
                StepLeader(message);
                break;
            case RaftRole.Candidate or RaftRole.PreCandidate:
                StepCandidate(message);
                break;
            default:
                StepFollower(message);
                break;
        }
    }

    /// <summary>
    /// Proposes a command. The leader adds it to its log; a follower sends it on to the leader, from which only applying
    /// it says it got there, so a client retries with the same <see cref="ClientStamp"/> until it's applied.
    /// </summary>
    public Proposed Propose(Entry command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.Kind != EntryKind.Command)
            throw new ArgumentException("Only commands are proposed this way; use ChangeMembers for the membership.", nameof(command));
        return ProposeEntry(command);
    }

    /// <summary>
    /// Proposes a new configuration: the current one with one voter added, removed or changed at most, or other
    /// members or timings changed. Refused while another change isn't committed, and before the leader's no-op is (the
    /// fix to single-server changes found after the thesis).
    /// </summary>
    public Proposed ChangeMembers(Configuration next)
    {
        ArgumentNullException.ThrowIfNull(next);
        return ProposeEntry(new Entry(0, 0, EntryKind.Configuration) { Configuration = next });
    }

    /// <summary>
    /// Asks for a read that must see every write committed before it was asked (ReadIndex, §6.4). The answer comes in a
    /// later <see cref="Ready.Reads"/>, with this <paramref name="requestId"/>, unless no leader is known.
    /// </summary>
    public Proposed Read(long requestId)
    {
        if (Role == RaftRole.Leader)
        {
            ReadRequested(Id, requestId);
            return new Proposed(ProposeOutcome.Appended, _log.Committed, Term, Id);
        }
        if (Leader is { } leader)
        {
            Send(new RaftMessage(MessageKind.ReadIndex, Id, leader, Term) { Context = requestId });
            return new Proposed(ProposeOutcome.Forwarded, Leader: leader);
        }
        return new Proposed(ProposeOutcome.NoLeader);
    }

    /// <summary>Hands leadership to another voter (§3.10): it's brought up to date, then told to start an election at once.</summary>
    public Proposed TransferTo(string member)
    {
        if (Role != RaftRole.Leader)
            return new Proposed(ProposeOutcome.NoLeader, Leader: Leader, Why: "only the leader can hand leadership on");
        if (member == Id)
            return new Proposed(ProposeOutcome.Refused, Leader: Id, Why: "it leads already");
        if (Configuration.Find(member) is not { Votes: true })
            return new Proposed(ProposeOutcome.Refused, Leader: Id, Why: $"{member} isn't a voter");
        StartTransfer(member);
        return new Proposed(ProposeOutcome.Appended, Leader: Id);
    }

    /// <summary>
    /// The host has written a snapshot of its state machine as of <paramref name="index"/>, which it has applied: the
    /// log before it is let go, and the snapshot is what's sent to followers that need it.
    /// </summary>
    public void Compact(long index, ReadOnlyMemory<byte> data)
    {
        if (index <= _log.Snapshot.Meta.Index)
            return;
        var configuration = _log.ConfigurationAt(index).Configuration;
        _log.Compact(index, configuration, data);
    }

    /// <summary>The latest snapshot, as held to send to followers.</summary>
    public Snapshot Snapshot => _log.Snapshot;

    /// <summary>Whether there's anything for the host to do.</summary>
    public bool HasReady =>
        _messages.Count > 0 || _readStates.Count > 0 || _log.Unsaved is not null || _log.Stable < _log.Last
        || _log.Committed > _log.Applied || HardNow != _savedHard || Soft != _reportedSoft;

    /// <summary>
    /// What there is to do. The host must save, send, apply and answer reads in that order, then call
    /// <see cref="Advance"/> before taking another.
    /// </summary>
    public Ready TakeReady()
    {
        if (_readyTaken)
            throw new InvalidOperationException("The last Ready hasn't been advanced yet.");
        var hard = HardNow;
        var entries = _log.Unstable();
        var snapshot = _log.TakeUnsaved();
        var committed = _log.ToApply();
        var ready = new Ready
        {
            HardState = hard != _savedHard ? hard : null,
            MustSync = hard.Term != _savedHard.Term || hard.Vote != _savedHard.Vote || entries.Count > 0 || snapshot is not null,
            Entries = entries,
            Snapshot = snapshot,
            Messages = [.. _messages],
            Committed = committed,
            Reads = [.. _readStates],
            Soft = Soft != _reportedSoft ? Soft : null,
        };
        _messages.Clear();
        _readStates.Clear();
        _savedHard = hard;
        _reportedSoft = Soft;
        _readyLast = entries.Count > 0 ? entries[^1].Index : -1;
        _readyLastTerm = entries.Count > 0 ? entries[^1].Term : 0;
        _readyApplied = committed.Count > 0 ? committed[^1].Index : _log.Applied;
        _readyTaken = true;
        return ready;
    }

    /// <summary>The host has done what the last <see cref="Ready"/> asked.</summary>
    public void Advance()
    {
        if (!_readyTaken)
            return;
        _readyTaken = false;
        _log.Saved(_readyLast, _readyLastTerm, _readyApplied);
        if (Role == RaftRole.Leader)
        {
            // The leader counts its own entries only once they're saved, so a host can't commit what it hasn't.
            if (MaybeCommit())
                BroadcastAppend(sendIfEmpty: true);
        }
    }

    private HardState HardNow => new(Term, Vote, _log.Committed);

    // ───── Elections ─────

    private bool InLease =>
        _options.CheckQuorum && (_startGuard || (Leader is not null && _electionElapsed < _electionTicks));

    private void TickElection()
    {
        _electionElapsed++;
        if (_electionElapsed >= _electionTicks)
            _startGuard = false;
        if (Promotable && _electionElapsed >= _randomizedTimeout)
        {
            _electionElapsed = 0;
            Campaign(preVote: _options.PreVote, transfer: false);
        }
    }

    private void Campaign(bool preVote, bool transfer)
    {
        if (!Promotable)
            return;
        if (preVote)
            BecomePreCandidate();
        else
            BecomeCandidate();
        var kind = Role == RaftRole.PreCandidate ? MessageKind.PreVote : MessageKind.Vote;
        var term = Role == RaftRole.PreCandidate ? Term + 1 : Term;
        if (Tally(Id, granted: true))
            return; // a group of one
        foreach (var voter in Configuration.Voters)
        {
            if (voter.Id != Id)
                Send(new RaftMessage(kind, Id, voter.Id, term) { Index = _log.Last, LogTerm = _log.LastTerm, Transfer = transfer });
        }
    }

    // Counts a vote; says whether the election is over (won, or lost).
    private bool Tally(string from, bool granted)
    {
        if (Configuration.Find(from) is not { Votes: true })
            return false;
        _votes.TryAdd(from, granted);
        var yes = _votes.Count(v => v.Value);
        var no = _votes.Count - yes;
        var quorum = Configuration.Quorum;
        if (yes >= quorum)
        {
            if (Role == RaftRole.PreCandidate)
                Campaign(preVote: false, transfer: false); // PreVote won: the real election, in the next term
            else
                BecomeLeader();
            return true;
        }
        if (no >= quorum)
        {
            BecomeFollower(Term, null);
            return true;
        }
        return false;
    }

    private void StepVote(RaftMessage message)
    {
        // A vote can be given to the member voted for already, or by a member without a vote or leader in this term;
        // a PreVote for a later term always may be.
        var canVote = Vote == message.From
            || (Vote is null && Leader is null)
            || (message.Kind == MessageKind.PreVote && message.Term > Term);
        var granted = canVote && _log.IsUpToDate(message.Index, message.LogTerm);
        if (message.Kind == MessageKind.PreVote)
        {
            Send(new RaftMessage(MessageKind.PreVoteResponse, Id, message.From, granted ? message.Term : Term) { Reject = !granted });
            return;
        }
        if (granted)
        {
            _electionElapsed = 0;
            Vote = message.From;
        }
        Send(new RaftMessage(MessageKind.VoteResponse, Id, message.From, Term) { Reject = !granted });
    }

    private void StepCandidate(RaftMessage message)
    {
        switch (message.Kind)
        {
            case MessageKind.Append or MessageKind.Heartbeat or MessageKind.Snapshot:
                // Someone has won this term.
                BecomeFollower(message.Term, message.From);
                StepFollower(message);
                break;
            case MessageKind.PreVoteResponse when Role == RaftRole.PreCandidate:
            case MessageKind.VoteResponse when Role == RaftRole.Candidate:
                Tally(message.From, !message.Reject);
                break;
            case MessageKind.TimeoutNow:
                break; // already in an election
            case MessageKind.ReadIndex:
                Send(new RaftMessage(MessageKind.ReadIndexResponse, Id, message.From, Term) { Context = message.Context, Index = -1 });
                break;
        }
    }

    private void BecomeFollower(long term, string? leader)
    {
        var wasLeader = Role == RaftRole.Leader;
        if (term != Term)
        {
            Term = term;
            Vote = null;
        }
        Role = RaftRole.Follower;
        Leader = leader;
        _votes.Clear();
        _electionElapsed = 0;
        ResetElectionTimer();
        _transferee = null;
        if (wasLeader)
        {
            _progress.Clear();
            _departing.Clear();
            FailReads();
        }
    }

    private void BecomePreCandidate()
    {
        // Neither the term nor the vote changes: only asking.
        Role = RaftRole.PreCandidate;
        Leader = null;
        _votes.Clear();
        ResetElectionTimer();
    }

    private void BecomeCandidate()
    {
        Term++;
        Vote = Id;
        Role = RaftRole.Candidate;
        Leader = null;
        _votes.Clear();
        ResetElectionTimer();
    }

    private void BecomeLeader()
    {
        Role = RaftRole.Leader;
        Leader = Id;
        _votes.Clear();
        _electionElapsed = 0;
        _heartbeatElapsed = 0;
        _transferee = null;
        _leaseBroken = false;
        _progress.Clear();
        _departing.Clear();
        foreach (var member in Configuration.Members)
        {
            if (member.Id != Id)
                _progress[member.Id] = new Progress(_log.Last + 1, _options.Window);
        }
        // An entry of its own term: until it's committed the leader doesn't know what's committed, serves no reads and
        // changes no members (§6.4, and the fix to §4.1).
        _noOpIndex = _log.Last + 1;
        _log.Append(new Entry(Term, _noOpIndex, EntryKind.NoOp));
        _pendingConfigurationIndex = _options.UnsafeSkipNoOpRule ? ConfigurationIndex : _noOpIndex;
        BroadcastAppend();
    }

    private void ResetElectionTimer()
    {
        // A witness waits two to three times as long, so a voter usually wins first (Q519).
        var witness = Configuration.Find(Id) is { Role: MemberRole.Witness };
        var low = witness ? 2 * _electionTicks : _electionTicks;
        _randomizedTimeout = low + _options.Random.Next(_electionTicks);
    }

    private void SetTimings()
    {
        var tick = Math.Max(1, _options.TickMs);
        _heartbeatTicks = Math.Max(1, (int)Math.Round(Configuration.Timing.HeartbeatMs / (double)tick));
        _electionTicks = Math.Max(_heartbeatTicks * 3, (int)Math.Round(Configuration.Timing.ElectionMs / (double)tick));
    }

    // ───── Following ─────

    private void StepFollower(RaftMessage message)
    {
        switch (message.Kind)
        {
            case MessageKind.Append:
                Heard(message.From);
                HandleAppend(message);
                break;
            case MessageKind.Heartbeat:
                Heard(message.From);
                if (message.Commit > _log.Committed)
                    _log.CommitTo(Math.Min(message.Commit, _log.Last));
                Send(new RaftMessage(MessageKind.HeartbeatResponse, Id, message.From, Term) { Context = message.Context, Index = _log.Last });
                break;
            case MessageKind.Snapshot:
                Heard(message.From);
                HandleSnapshot(message);
                break;
            case MessageKind.TimeoutNow:
                if (Promotable)
                    Campaign(preVote: false, transfer: true);
                break;
            case MessageKind.Propose:
                if (Leader is { } leader)
                    Send(message with { From = Id, To = leader });
                break;
            case MessageKind.ReadIndex:
                // A read sent on to a member that has stopped leading: it fails, and is asked again.
                Send(new RaftMessage(MessageKind.ReadIndexResponse, Id, message.From, Term) { Context = message.Context, Index = -1 });
                break;
            case MessageKind.ReadIndexResponse:
                _readStates.Add(new ReadState(message.Context, message.Index));
                break;
        }
    }

    private void Heard(string leader)
    {
        _electionElapsed = 0;
        Leader = leader;
    }

    private void HandleAppend(RaftMessage message)
    {
        if (message.Index < _log.Committed)
        {
            // Old, or sent again: what's committed here matches the leader already.
            Send(new RaftMessage(MessageKind.AppendResponse, Id, message.From, Term) { Index = _log.Committed });
            return;
        }
        var lastNew = _log.TryAppend(message.Index, message.LogTerm, message.Entries, out var cut);
        if (lastNew is { } last)
        {
            ConfigurationChanged(cut, message.Entries);
            _log.CommitTo(Math.Min(message.Commit, last));
            Send(new RaftMessage(MessageKind.AppendResponse, Id, message.From, Term) { Index = last });
            return;
        }
        // Refused: hint where the logs may agree, skipping a term at a time.
        var hint = _log.ConflictHint(message.Index, message.LogTerm);
        Send(new RaftMessage(MessageKind.AppendResponse, Id, message.From, Term)
        {
            Index = message.Index,
            Reject = true,
            Hint = hint,
            HintTerm = _log.TermAt(hint) ?? 0,
        });
    }

    private void HandleSnapshot(RaftMessage message)
    {
        var chunk = message.Chunk;
        if (chunk is null)
            return;
        var meta = chunk.Meta;
        RaftMessage Answer(long hint, bool reject = false) =>
            new(MessageKind.SnapshotResponse, Id, message.From, Term) { Index = meta.Index, LogTerm = meta.Term, Hint = hint, Reject = reject };

        if (meta.Index <= _log.Committed)
        {
            // This member has it all already.
            _incoming = null;
            Send(Answer(chunk.Total) with { Commit = _log.Committed });
            return;
        }
        if (chunk.Total > _options.MaxSnapshotBytes || chunk.Total < 0)
        {
            Send(Answer(0, reject: true));
            return;
        }
        if (_incoming is not { } incoming || incoming.Meta.Index != meta.Index || incoming.Meta.Term != meta.Term || incoming.Leader != message.From || incoming.Term != Term
            || incoming.Data.Length != chunk.Total)
        {
            if (chunk.Offset != 0)
            {
                Send(Answer(0)); // start again from the beginning
                return;
            }
            incoming = _incoming = new Incoming(message.From, Term, meta, new byte[chunk.Total]);
        }
        if (chunk.Offset != incoming.Received)
        {
            Send(Answer(incoming.Received)); // out of place: say where it's up to
            return;
        }
        if (chunk.Offset + chunk.Data.Length > chunk.Total)
        {
            Send(Answer(incoming.Received, reject: true));
            return;
        }
        chunk.Data.Span.CopyTo(incoming.Data.AsSpan((int)chunk.Offset));
        incoming.Received += chunk.Data.Length;
        if (incoming.Received < chunk.Total)
        {
            Send(Answer(incoming.Received));
            return;
        }
        _incoming = null;
        if (_log.Restore(new Snapshot(meta, incoming.Data)))
        {
            (Configuration, ConfigurationIndex) = (meta.Configuration, meta.Index);
            SetTimings();
        }
        Send(Answer(chunk.Total) with { Commit = _log.Committed });
    }

    // A configuration takes effect as it's added, and a log cut back past one goes back to the one before (§4.1).
    private void ConfigurationChanged(bool cut, IReadOnlyList<Entry> added)
    {
        if (!cut && !added.Any(e => e.Kind == EntryKind.Configuration))
            return;
        var (configuration, index) = _log.ConfigurationAt(_log.Last);
        if (index == ConfigurationIndex && configuration.Same(Configuration))
            return;
        Configuration = configuration;
        ConfigurationIndex = index;
        SetTimings();
        if (Role == RaftRole.Leader)
            SyncProgress();
    }

    // ───── Leading ─────

    private void TickLeader()
    {
        _heartbeatElapsed++;
        _electionElapsed++;
        if (_electionElapsed >= _electionTicks)
        {
            _electionElapsed = 0;
            if (_options.CheckQuorum && !QuorumActive())
            {
                BecomeFollower(Term, null);
                return;
            }
        }
        if (_transferee is not null && ++_transferElapsed >= _electionTicks)
            _transferee = null; // it didn't take: lead on
        if (_departing.Count > 0 && ConfigurationIndex <= _log.Committed)
        {
            foreach (var id in _departing.Keys.ToList())
            {
                if (--_departing[id] <= 0)
                {
                    _departing.Remove(id);
                    _progress.Remove(id);
                }
            }
        }
        foreach (var (id, progress) in _progress)
        {
            if (progress.State == ProgressState.Snapshot && ++progress.SnapshotTicks >= 2 * _heartbeatTicks)
            {
                progress.SnapshotTicks = 0;
                SendSnapshotChunk(id, progress); // no answer: send the piece again
            }
        }
        if (_heartbeatElapsed >= _heartbeatTicks)
        {
            _heartbeatElapsed = 0;
            BroadcastHeartbeat();
        }
        HandWitnessLeadershipOn();
    }

    // Counts the voters heard from since the last check, and starts the next period.
    private bool QuorumActive()
    {
        var active = Configuration.Find(Id) is { Votes: true } ? 1 : 0;
        foreach (var voter in Configuration.Voters)
        {
            if (voter.Id != Id && _progress.TryGetValue(voter.Id, out var progress) && progress.RecentActive)
                active++;
        }
        foreach (var progress in _progress.Values)
            progress.RecentActive = false;
        return active >= Configuration.Quorum;
    }

    private void StepLeader(RaftMessage message)
    {
        switch (message.Kind)
        {
            case MessageKind.Propose:
                foreach (var entry in message.Entries)
                    ProposeEntry(entry);
                return;
            case MessageKind.ReadIndex:
                ReadRequested(message.From, message.Context);
                return;
        }
        if (!_progress.TryGetValue(message.From, out var progress))
            return;
        progress.RecentActive = true;
        switch (message.Kind)
        {
            case MessageKind.AppendResponse:
                AppendAnswered(message, progress);
                break;
            case MessageKind.HeartbeatResponse:
                progress.Heard();
                if (message.Context > progress.HeartbeatAck)
                    progress.HeartbeatAck = message.Context;
                if (progress.Match < _log.Last)
                    SendAppend(message.From, progress);
                ReleaseReads();
                break;
            case MessageKind.SnapshotResponse:
                SnapshotAnswered(message, progress);
                break;
        }
    }

    private void AppendAnswered(RaftMessage message, Progress progress)
    {
        if (message.Reject)
        {
            var hint = message.HintTerm > 0 ? _log.ConflictHint(message.Hint, message.HintTerm) : message.Hint;
            if (progress.Refused(message.Index, hint))
                SendAppend(message.From, progress);
            return;
        }
        var wasPaused = progress.IsPaused;
        if (progress.Matched(message.Index))
        {
            if (progress.State == ProgressState.Probe)
                progress.BecomeReplicate();
            if (MaybeCommit())
                BroadcastAppend(sendIfEmpty: true);
            else if (wasPaused)
                SendAppend(message.From, progress);
            // Send whatever else it lacks, as far as the window goes.
            while (progress.Next <= _log.Last && !progress.IsPaused && SendAppend(message.From, progress))
            {
            }
            if (_transferee == message.From && progress.Match == _log.Last)
                Send(new RaftMessage(MessageKind.TimeoutNow, Id, message.From, Term));
            HandWitnessLeadershipOn();
        }
        else if (wasPaused && !progress.IsPaused)
        {
            SendAppend(message.From, progress);
        }
    }

    private void SnapshotAnswered(RaftMessage message, Progress progress)
    {
        if (progress.State != ProgressState.Snapshot || progress.Sending is not { } sending
            || message.Index != sending.Meta.Index || message.LogTerm != sending.Meta.Term)
        {
            return; // about another snapshot, or answered already
        }
        if (message.Reject)
        {
            progress.BecomeProbe();
            SendAppend(message.From, progress);
            return;
        }
        progress.SnapshotTicks = 0;
        if (message.Hint >= sending.Data.Length)
        {
            progress.Matched(Math.Max(sending.Meta.Index, Math.Min(message.Commit, _log.Last)));
            progress.BecomeProbe();
            SendAppend(message.From, progress);
            return;
        }
        progress.SnapshotAcked = message.Hint;
        SendSnapshotChunk(message.From, progress);
    }

    private Proposed ProposeEntry(Entry entry)
    {
        if (Role != RaftRole.Leader)
        {
            if (Leader is { } leader)
            {
                Send(new RaftMessage(MessageKind.Propose, Id, leader, Term) { Entries = [entry] });
                return new Proposed(ProposeOutcome.Forwarded, Leader: leader);
            }
            return new Proposed(ProposeOutcome.NoLeader);
        }
        if (_transferee is not null)
            return new Proposed(ProposeOutcome.Refused, Leader: Id, Why: $"leadership is being handed to {_transferee}");
        if (entry.Kind == EntryKind.Configuration)
        {
            if (WhyNotChange(entry.Configuration!) is { } why)
                return new Proposed(ProposeOutcome.Refused, Leader: Id, Why: why);
        }
        else if (entry.Kind != EntryKind.Command)
        {
            return new Proposed(ProposeOutcome.Refused, Leader: Id, Why: "only commands and configurations are proposed");
        }
        var index = _log.Last + 1;
        _log.Append(entry with { Term = Term, Index = index });
        if (entry.Kind == EntryKind.Configuration)
        {
            _pendingConfigurationIndex = index;
            ConfigurationChanged(cut: false, [_log.At(index)]);
        }
        BroadcastAppend();
        return new Proposed(ProposeOutcome.Appended, index, Term, Id);
    }

    private string? WhyNotChange(Configuration next)
    {
        if (_pendingConfigurationIndex > _log.Committed)
        {
            return _pendingConfigurationIndex == _noOpIndex
                ? "this leader hasn't yet committed an entry of its own term; try again in a moment"
                : "another change to the members isn't committed yet";
        }
        if (next.VotersChangedFrom(Configuration) > 1)
            return "only one voter can be added or removed at a time";
        if (!next.Voters.Any())
            return "a group needs at least one voter";
        if (next.Timing.HeartbeatMs <= 0 || next.Timing.ElectionMs < 2 * next.Timing.HeartbeatMs)
            return "the election timeout must be at least twice the heartbeat";
        return null;
    }

    // Keeps the leader's progress in step with the configuration, as members come and go.
    private void SyncProgress()
    {
        foreach (var member in Configuration.Members)
        {
            if (member.Id != Id && !_progress.ContainsKey(member.Id))
                _progress[member.Id] = new Progress(_log.Last, _options.Window) { Match = 0 };
        }
        foreach (var id in _progress.Keys.Where(id => !Configuration.Contains(id)))
            _departing.TryAdd(id, _electionTicks);
        foreach (var id in _departing.Keys.Where(Configuration.Contains).ToList())
            _departing.Remove(id); // added back, as when the change that took it out was cut from the log
        if (_transferee is not null && !Configuration.Contains(_transferee))
            _transferee = null;
    }

    private bool MaybeCommit()
    {
        var voters = Configuration.Voters.ToList();
        if (voters.Count == 0)
            return false;
        var matches = new List<long>(voters.Count);
        foreach (var voter in voters)
        {
            if (voter.Id == Id)
                matches.Add(_log.Stable);
            else if (_progress.TryGetValue(voter.Id, out var progress))
                matches.Add(progress.Match);
            else
                matches.Add(0);
        }
        matches.Sort();
        var quorumIndex = matches[voters.Count - Configuration.Quorum];
        // Only entries of the leader's own term are committed by counting (§5.4.2, Figure 8).
        if (quorumIndex <= _log.Committed || _log.TermAt(quorumIndex) != Term)
            return false;
        _log.CommitTo(quorumIndex);
        AfterCommit();
        return true;
    }

    private void AfterCommit()
    {
        if (CommittedInTerm && _readsBeforeCommit.Count > 0)
        {
            var waiting = _readsBeforeCommit.ToList();
            _readsBeforeCommit.Clear();
            foreach (var (from, id) in waiting)
                ReadRequested(from, id);
        }
        // A leader that the committed configuration no longer has as a voter steps down, first telling the voter most
        // up to date to start an election, so the group needn't wait for a timeout (§4.2.2).
        if (ConfigurationIndex <= _log.Committed && Configuration.Find(Id) is not { Votes: true })
        {
            var best = _progress.Where(p => Configuration.Find(p.Key) is { Role: MemberRole.Voter })
                .OrderByDescending(p => p.Value.Match).ThenBy(p => p.Key, StringComparer.Ordinal).FirstOrDefault();
            if (best.Key is { } next && best.Value.Match == _log.Last)
                Send(new RaftMessage(MessageKind.TimeoutNow, Id, next, Term));
            BecomeFollower(Term, null);
        }
    }

    // With sendIfEmpty, a follower that has every entry is sent an empty append all the same, to tell it the new
    // commit index without waiting for a heartbeat.
    private void BroadcastAppend(bool sendIfEmpty = false)
    {
        foreach (var (id, progress) in _progress)
            SendAppend(id, progress, sendIfEmpty);
    }

    // Sends a follower what it lacks, or the snapshot. Says whether any entries went.
    private bool SendAppend(string to, Progress progress, bool sendIfEmpty = false)
    {
        if (progress.State == ProgressState.Snapshot)
            return false;
        if (progress.IsPaused)
            return false;
        var prevIndex = progress.Next - 1;
        if (_log.TermAt(prevIndex) is not { } prevTerm)
        {
            // Compacted: it needs the snapshot.
            progress.BecomeSnapshot(_log.Snapshot);
            SendSnapshotChunk(to, progress);
            return true;
        }
        var entries = _log.Slice(progress.Next, _log.Last, _options.MaxAppendBytes);
        if (entries.Count == 0 && progress.State == ProgressState.Replicate && progress.Match >= _log.Last && !sendIfEmpty)
            return false; // it has everything: heartbeats carry the commit index
        Send(new RaftMessage(MessageKind.Append, Id, to, Term) { Index = prevIndex, LogTerm = prevTerm, Entries = entries, Commit = _log.Committed });
        progress.Sent(entries.Count > 0 ? entries[^1].Index : prevIndex, entries.Count);
        return entries.Count > 0;
    }

    private void SendSnapshotChunk(string to, Progress progress)
    {
        if (progress.Sending is not { } snapshot)
            return;
        var total = snapshot.Data.Length;
        var offset = (int)Math.Min(progress.SnapshotAcked, total);
        var length = Math.Min(_options.SnapshotChunkBytes, total - offset);
        Send(new RaftMessage(MessageKind.Snapshot, Id, to, Term)
        {
            Chunk = new SnapshotChunk(snapshot.Meta, offset, total, snapshot.Data.Slice(offset, length)),
        });
        progress.SnapshotTicks = 0;
    }

    private void BroadcastHeartbeat(long? context = null)
    {
        var seq = context ?? ++_heartbeatSeq;
        _heartbeatSentAt[seq] = _now;
        if (_heartbeatSentAt.Count > 1024)
        {
            foreach (var old in _heartbeatSentAt.Keys.Where(k => k < seq - 512).ToList())
                _heartbeatSentAt.Remove(old);
        }
        foreach (var (id, progress) in _progress)
        {
            Send(new RaftMessage(MessageKind.Heartbeat, Id, id, Term) { Commit = Math.Min(progress.Match, _log.Committed), Context = seq });
        }
    }

    private void StartTransfer(string member)
    {
        _transferee = member;
        _transferElapsed = 0;
        _leaseBroken = true; // the new leader won't wait for this one's lease to run out
        if (_progress.TryGetValue(member, out var progress))
        {
            if (progress.Match == _log.Last)
                Send(new RaftMessage(MessageKind.TimeoutNow, Id, member, Term));
            else
                SendAppend(member, progress);
        }
    }

    // A witness that leads does so only to bring a voter up to date and hand over to it (Q519).
    private void HandWitnessLeadershipOn()
    {
        if (Role != RaftRole.Leader || _transferee is not null || Configuration.Find(Id) is not { Role: MemberRole.Witness })
            return;
        if (!CommittedInTerm)
            return;
        var ready = _progress.Where(p => Configuration.Find(p.Key) is { Role: MemberRole.Voter } && p.Value.Match == _log.Last && p.Value.RecentActive)
            .Select(p => p.Key).Order(StringComparer.Ordinal).FirstOrDefault();
        if (ready is not null)
            StartTransfer(ready);
    }

    // ───── Reads ─────

    private void ReadRequested(string from, long id)
    {
        if (Role != RaftRole.Leader)
        {
            AnswerRead(from, id, -1);
            return;
        }
        if (!CommittedInTerm)
        {
            _readsBeforeCommit.Add((from, id)); // it doesn't know what's committed yet
            return;
        }
        var index = _log.Committed;
        var voters = Configuration.Voters.ToList();
        if (voters.Count == 1 && voters[0].Id == Id)
        {
            AnswerRead(from, id, index);
            return;
        }
        if (Configuration.Timing.Lease && LeaseHolds())
        {
            LeaseReads++;
            AnswerRead(from, id, index);
            return;
        }
        var seq = ++_heartbeatSeq;
        _reads.Add(new PendingRead(seq, index, from, id));
        BroadcastHeartbeat(seq);
    }

    // The lease: a majority answered a heartbeat sent less than an election timeout ago, less a margin for clocks that
    // run at slightly different rates and for ticks' granularity. Those followers ignore elections until then.
    private bool LeaseHolds()
    {
        if (_leaseBroken || _transferee is not null)
            return false;
        var acked = QuorumHeartbeatAck();
        if (acked == 0 || !_heartbeatSentAt.TryGetValue(acked, out var sentAt))
            return false;
        var margin = 2 + (int)Math.Ceiling(_electionTicks * 0.05);
        return _now - sentAt < _electionTicks - margin;
    }

    private long QuorumHeartbeatAck()
    {
        var voters = Configuration.Voters.ToList();
        var acks = new List<long>(voters.Count);
        foreach (var voter in voters)
        {
            if (voter.Id == Id)
                acks.Add(_heartbeatSeq);
            else
                acks.Add(_progress.TryGetValue(voter.Id, out var progress) ? progress.HeartbeatAck : 0);
        }
        acks.Sort();
        return acks.Count == 0 ? 0 : acks[voters.Count - Configuration.Quorum];
    }

    private void ReleaseReads()
    {
        if (_reads.Count == 0)
            return;
        var acked = QuorumHeartbeatAck();
        var released = 0;
        foreach (var read in _reads)
        {
            if (read.Seq > acked)
                break;
            AnswerRead(read.From, read.Id, read.Index);
            released++;
        }
        _reads.RemoveRange(0, released);
    }

    private void AnswerRead(string from, long id, long index)
    {
        if (from == Id)
            _readStates.Add(new ReadState(id, index));
        else
            Send(new RaftMessage(MessageKind.ReadIndexResponse, Id, from, Term) { Context = id, Index = index });
    }

    private void FailReads()
    {
        foreach (var read in _reads)
            AnswerRead(read.From, read.Id, -1);
        foreach (var (from, id) in _readsBeforeCommit)
            AnswerRead(from, id, -1);
        _reads.Clear();
        _readsBeforeCommit.Clear();
    }

    private void Send(RaftMessage message) => _messages.Add(message);

    private sealed record PendingRead(long Seq, long Index, string From, long Id);

    private sealed class Incoming(string leader, long term, SnapshotMeta meta, byte[] data)
    {
        public string Leader => leader;

        public long Term => term;

        public SnapshotMeta Meta => meta;

        public byte[] Data => data;

        public long Received { get; set; }
    }
}
