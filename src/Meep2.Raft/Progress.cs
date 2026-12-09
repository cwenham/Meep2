namespace Meep2.Raft;

/// <summary>How the leader is sending a follower its log.</summary>
internal enum ProgressState
{
    /// <summary>Finding where the logs agree: one append at a time, each waiting for its answer or a heartbeat.</summary>
    Probe,

    /// <summary>The logs agree: appends go as fast as the window allows, not waiting for answers.</summary>
    Replicate,

    /// <summary>The follower needs entries the leader has compacted, so it's sent the snapshot, a piece at a time.</summary>
    Snapshot,
}

/// <summary>What the leader knows of one member, as etcd's <c>tracker.Progress</c>.</summary>
internal sealed class Progress(long next, int window)
{
    /// <summary>The highest index known to match the leader's log.</summary>
    public long Match { get; set; }

    /// <summary>The next index to send.</summary>
    public long Next { get; set; } = next;

    public ProgressState State { get; private set; } = ProgressState.Probe;

    /// <summary>In <see cref="ProgressState.Probe"/>, whether an append has gone and its answer hasn't come.</summary>
    public bool ProbeSent { get; set; }

    /// <summary>Whether anything has come from it since the leader last checked it has a majority (CheckQuorum).</summary>
    public bool RecentActive { get; set; } = true;

    /// <summary>The highest heartbeat number it has answered, for reads and the lease.</summary>
    public long HeartbeatAck { get; set; }

    /// <summary>The last index of each append sent and not yet answered, oldest first.</summary>
    public Queue<long> Inflight { get; } = new();

    /// <summary>The snapshot being sent, in <see cref="ProgressState.Snapshot"/>.</summary>
    public Snapshot? Sending { get; private set; }

    /// <summary>How many bytes of <see cref="Sending"/> the follower has said it holds.</summary>
    public long SnapshotAcked { get; set; }

    /// <summary>Ticks since a piece of the snapshot went, to send it again if no answer comes.</summary>
    public int SnapshotTicks { get; set; }

    public bool IsPaused => State switch
    {
        ProgressState.Probe => ProbeSent,
        ProgressState.Replicate => Inflight.Count >= window,
        _ => true,
    };

    public void BecomeProbe()
    {
        // After a snapshot, carry on after it.
        Next = State == ProgressState.Snapshot && Sending is { } sent ? Math.Max(Match + 1, sent.Meta.Index + 1) : Match + 1;
        State = ProgressState.Probe;
        ProbeSent = false;
        Inflight.Clear();
        Sending = null;
    }

    public void BecomeReplicate()
    {
        State = ProgressState.Replicate;
        Next = Match + 1;
        ProbeSent = false;
        Inflight.Clear();
    }

    public void BecomeSnapshot(Snapshot snapshot)
    {
        State = ProgressState.Snapshot;
        Sending = snapshot;
        SnapshotAcked = 0;
        SnapshotTicks = 0;
        Inflight.Clear();
    }

    /// <summary>An answer says the follower matches through <paramref name="index"/>. Says whether that's news.</summary>
    public bool Matched(long index)
    {
        var news = index > Match;
        if (news)
            Match = index;
        Next = Math.Max(Next, index + 1);
        ProbeSent = false;
        while (Inflight.Count > 0 && Inflight.Peek() <= index)
            Inflight.Dequeue();
        return news;
    }

    /// <summary>
    /// An append to <paramref name="rejected"/> was refused, and the follower hints it may match at <paramref name="hint"/>.
    /// Says whether it moved Next; a refusal that's out of date (answered already) changes nothing.
    /// </summary>
    public bool Refused(long rejected, long hint)
    {
        if (State == ProgressState.Replicate)
        {
            if (rejected <= Match)
                return false;
            BecomeProbe();
            return true;
        }
        if (Next - 1 != rejected)
            return false;
        Next = Math.Max(Math.Min(rejected, hint + 1), Match + 1);
        ProbeSent = false;
        return true;
    }

    /// <summary>An append that goes now, ending at <paramref name="last"/>.</summary>
    public void Sent(long last, int count)
    {
        switch (State)
        {
            case ProgressState.Replicate when count > 0:
                Next = last + 1;
                Inflight.Enqueue(last);
                break;
            case ProgressState.Probe:
                ProbeSent = true;
                break;
        }
    }

    /// <summary>A heartbeat answer frees the window by one, as etcd does, so a lost append can't stall a follower for good.</summary>
    public void Heard()
    {
        ProbeSent = false;
        if (State == ProgressState.Replicate && Inflight.Count >= window && Inflight.Count > 0)
            Inflight.Dequeue();
    }
}
