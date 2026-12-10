namespace Meep2.Daemon.Standby;

/// <summary>
/// A follower's fence against a deposed leader (standby.md, Q570): it knows the newest term it has seen, from its own
/// Raft or from frames, and refuses frames stamped with an older one. The leader that sent them hears it's fenced, and
/// stops.
/// </summary>
internal sealed class StandbyFence
{
    /// <summary>The newest term seen.</summary>
    public long Seen { get; private set; }

    /// <summary>Notes the term this daemon's Raft is in.</summary>
    public void Observe(long term) => Seen = Math.Max(Seen, term);

    /// <summary>Whether to take a frame stamped with <paramref name="term"/>; a newer term is noted.</summary>
    public bool Admit(long term)
    {
        if (term < Seen)
            return false;
        Seen = term;
        return true;
    }
}
