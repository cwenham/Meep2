namespace Meep2.Daemon.Raft;

/// <summary>
/// What a member's frames say of its clock and of its silences (raft.md, "Clocks" and "A failure detector that only
/// reports"): the offset from the frame with the shortest round trip in the last minute, as NTP takes it, and phi, how
/// unlikely the silence so far is given the gaps seen. Neither starts anything; they're reported.
/// </summary>
internal sealed class RaftClock
{
    /// <summary>How far apart clocks may be before a notice says so.</summary>
    public static readonly TimeSpan Noticeable = TimeSpan.FromSeconds(1);

    /// <summary>The phi past which a member is called suspect.</summary>
    public const double SuspectPhi = 8;

    private const long SampleMs = 60_000;
    private const int Gaps = 200;

    private readonly Queue<(long At, double Trip, double Offset)> _samples = new();
    private readonly Queue<double> _gaps = new();
    private long? _lastHeard;

    /// <summary>The <c>sent</c> of the last frame from the member, and when it arrived on this daemon's steady clock.</summary>
    public (long Sent, long ArrivedTicks)? LastFrame { get; private set; }

    /// <summary>Whether the offset was past <see cref="Noticeable"/> when last told.</summary>
    public bool OffNoticed { get; set; }

    /// <summary>
    /// A frame arrived from the member at <paramref name="nowMs"/> (steady, in milliseconds) and <paramref name="wallMs"/>
    /// (this daemon's clock, Unix milliseconds). If it echoes one of ours, a sample of the offset is taken.
    /// </summary>
    public void Heard(long sent, long echo, long held, long nowMs, long wallMs, long arrivedTicks)
    {
        if (_lastHeard is { } last)
        {
            _gaps.Enqueue(Math.Max(1, nowMs - last));
            while (_gaps.Count > Gaps)
                _gaps.Dequeue();
        }
        _lastHeard = nowMs;
        LastFrame = (sent, arrivedTicks);
        if (echo <= 0)
            return;
        // Our echo left at `echo` by our clock; theirs left at `sent` by theirs, `held` after ours arrived.
        var trip = wallMs - echo - held;
        if (trip < 0 || trip > 60_000)
            return;
        var offset = sent + trip / 2.0 - wallMs;
        _samples.Enqueue((nowMs, trip, offset));
        while (_samples.Count > 0 && nowMs - _samples.Peek().At > SampleMs)
            _samples.Dequeue();
    }

    /// <summary>The offset and round trip of the best sample in the last minute.</summary>
    public (double OffsetMs, double TripMs)? Best(long nowMs)
    {
        while (_samples.Count > 0 && nowMs - _samples.Peek().At > SampleMs)
            _samples.Dequeue();
        if (_samples.Count == 0)
            return null;
        var best = _samples.MinBy(s => s.Trip);
        return (best.Offset, best.Trip);
    }

    /// <summary>Phi: how unlikely the silence since the last frame is, as -log10 of the chance of a gap that long.</summary>
    public double? Phi(long nowMs)
    {
        if (_lastHeard is not { } last || _gaps.Count < 4)
            return null;
        var mean = _gaps.Average();
        var deviation = Math.Max(Math.Sqrt(_gaps.Average(g => (g - mean) * (g - mean))), Math.Max(mean / 4, 10));
        var silence = nowMs - last;
        // The chance of a gap at least this long, if gaps are normally distributed, by the logistic approximation Akka uses.
        var y = (silence - mean) / deviation;
        var e = Math.Exp(-y * (1.5976 + 0.070566 * y * y));
        var p = silence > mean ? e / (1 + e) : 1 - 1 / (1 + e);
        return -Math.Log10(Math.Max(p, 1e-300));
    }
}
