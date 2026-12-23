using System.Threading.Channels;
using Meep2.Codec.State;

namespace Meep2.Runtime;

/// <summary>
/// Where standby pipelines run (standby.md): the daemon's Raft group, which says when a pipeline that says
/// <c>standby = on</c> may run here, and follows its state from the leader until then.
/// </summary>
public interface IStandbyGroup
{
    /// <summary>
    /// Waits until this daemon is to run the pipeline, following its state into <paramref name="settings"/>' folder
    /// meanwhile; then lets go of the folder and gives the lease the pipeline runs under.
    /// </summary>
    /// <param name="pipeline">The pipeline's name, which is the same on every member.</param>
    /// <param name="settings">Where and how its state is saved.</param>
    /// <param name="cancellationToken">Stops waiting, as when the pipeline is asked to stop.</param>
    Task<StandbyLease> ActiveAsync(string pipeline, StateSettings settings, CancellationToken cancellationToken);

    /// <summary>What a pipeline standing by is doing, for people: whom it follows, and how far it's come; or null.</summary>
    string? Describe(string pipeline);
}

/// <summary>
/// The terms a standby pipeline runs on here: the term its state is stamped with, which is the fence, and a token
/// cancelled when this daemon is no longer to run it (standby.md, Q570).
/// </summary>
public abstract class StandbyLease : IDisposable
{
    /// <summary>The leader's term, which every frame it writes carries as its epoch; null when the daemon is in no group (Q578).</summary>
    public abstract long? Term { get; }

    /// <summary>Cancelled when this daemon is no longer to run the pipeline: it doesn't lead, or a follower knows of a newer term.</summary>
    public abstract CancellationToken Lost { get; }

    /// <summary>Why the lease was lost, once it is.</summary>
    public abstract string? LostBecause { get; }

    /// <summary>Hands the group the pipeline's state as it's written, for its followers.</summary>
    public abstract void Serve(StateFeed feed);

    /// <summary>The pipeline has finished running under this lease.</summary>
    public abstract void Dispose();
}

/// <summary>
/// A standby leader's state as it's written (standby.md): each follower joins it, gets what catches it up, and then
/// every frame the store writes, as it's written. A follower that falls too far behind is cut off, and joins again.
/// </summary>
public sealed class StateFeed
{
    private readonly State.PipelineStore _store;
    private readonly Lock _lock = new();
    private readonly List<StateFeedReader> _readers = [];
    private bool _closed;

    internal StateFeed(State.PipelineStore store, string pipeline)
    {
        _store = store;
        Pipeline = pipeline;
    }

    /// <summary>The most frames a follower may be behind before it's cut off.</summary>
    public const int MaxFrames = 4096;

    /// <summary>The most bytes of frames a follower may be behind before it's cut off.</summary>
    public const long MaxBytes = 64L * 1024 * 1024;

    /// <summary>The pipeline.</summary>
    public string Pipeline { get; }

    /// <summary>The epoch the store writes in: the leader's term.</summary>
    public long Epoch => _store.Epoch;

    /// <summary>The sequence number of the last frame written.</summary>
    public long Sequence => _store.Sequence;

    /// <summary>Whether it has been closed, as when the pipeline stopped.</summary>
    public bool IsClosed
    {
        get
        {
            lock (_lock)
                return _closed;
        }
    }

    /// <summary>
    /// Joins a follower that's up to the frame <paramref name="sequence"/> of <paramref name="epoch"/>: with the store's
    /// flush held, works out what catches it up (Q571) and starts handing it every frame written after.
    /// </summary>
    /// <exception cref="InvalidOperationException">The feed is closed.</exception>
    /// <exception cref="IOException">The store's files can't be read back.</exception>
    public Task<StateFeedReader> JoinAsync(long epoch, long sequence, CancellationToken cancellationToken) =>
        _store.JoinAsync(this, epoch, sequence, cancellationToken);

    // Under the store's flush: the follower starts receiving from the next frame written.
    internal StateFeedReader Add(StateGeneration? snapshot, IReadOnlyList<ReadOnlyMemory<byte>> catchUp)
    {
        var reader = new StateFeedReader(this, snapshot, catchUp);
        lock (_lock)
        {
            if (_closed)
                throw new InvalidOperationException($"{Pipeline} isn't running here now.");
            _readers.Add(reader);
        }
        return reader;
    }

    internal void Remove(StateFeedReader reader)
    {
        lock (_lock)
            _readers.Remove(reader);
    }

    // Under the store's flush: each frame written goes to every follower.
    internal void Publish(IReadOnlyList<ReadOnlyMemory<byte>> frames)
    {
        if (frames.Count == 0)
            return;
        StateFeedReader[] readers;
        lock (_lock)
            readers = [.. _readers];
        foreach (var reader in readers)
        {
            foreach (var frame in frames)
            {
                if (!reader.Offer(frame))
                {
                    Remove(reader);
                    break;
                }
            }
        }
    }

    /// <summary>
    /// Cuts every follower off, to join again and start from a snapshot, as when the pipeline's text changed: the frames
    /// from now on number its modules another way.
    /// </summary>
    internal void Restart(string why)
    {
        StateFeedReader[] readers;
        lock (_lock)
        {
            readers = [.. _readers];
            _readers.Clear();
        }
        foreach (var reader in readers)
            reader.End(why);
    }

    /// <summary>Closes it, ending every follower's reading: the pipeline stopped, or the lease was lost.</summary>
    public void Close()
    {
        StateFeedReader[] readers;
        lock (_lock)
        {
            _closed = true;
            readers = [.. _readers];
            _readers.Clear();
        }
        foreach (var reader in readers)
            reader.End(null);
    }
}

/// <summary>One follower's reading of a <see cref="StateFeed"/>: what catches it up, then the frames as they're written.</summary>
public sealed class StateFeedReader : IDisposable
{
    private readonly StateFeed _feed;
    private readonly Channel<ReadOnlyMemory<byte>> _frames = Channel.CreateUnbounded<ReadOnlyMemory<byte>>(new UnboundedChannelOptions { SingleReader = true });
    private long _queuedBytes;
    private int _queued;

    internal StateFeedReader(StateFeed feed, StateGeneration? snapshot, IReadOnlyList<ReadOnlyMemory<byte>> catchUp)
    {
        _feed = feed;
        Snapshot = snapshot;
        CatchUp = catchUp;
    }

    /// <summary>The leader's newest snapshot, when the follower must start again from it; null when frames will do.</summary>
    public StateGeneration? Snapshot { get; }

    /// <summary>Frames to send before those written from now on: after the snapshot, or after where the follower was.</summary>
    public IReadOnlyList<ReadOnlyMemory<byte>> CatchUp { get; }

    /// <summary>Why it ended, if it was cut off rather than closed.</summary>
    public string? EndedBecause { get; private set; }

    /// <summary>The next frame written, waiting for one; false once it has ended.</summary>
    public async ValueTask<(bool Read, ReadOnlyMemory<byte> Frame)> ReadAsync(CancellationToken cancellationToken)
    {
        while (await _frames.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (_frames.Reader.TryRead(out var frame))
            {
                Interlocked.Add(ref _queuedBytes, -frame.Length);
                Interlocked.Decrement(ref _queued);
                return (true, frame);
            }
        }
        return (false, default);
    }

    // A frame written: false if the follower is too far behind, which ends it.
    internal bool Offer(ReadOnlyMemory<byte> frame)
    {
        if (Interlocked.Increment(ref _queued) > StateFeed.MaxFrames || Interlocked.Add(ref _queuedBytes, frame.Length) > StateFeed.MaxBytes)
        {
            End($"it fell more than {StateFeed.MaxFrames:N0} frames or {StateFeed.MaxBytes / (1024 * 1024)} MB behind");
            return false;
        }
        return _frames.Writer.TryWrite(frame);
    }

    internal void End(string? why)
    {
        EndedBecause ??= why;
        _frames.Writer.TryComplete();
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _feed.Remove(this);
        End(null);
    }
}
