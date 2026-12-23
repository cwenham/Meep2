using Meep2.Codec;
using Meep2.Codec.State;
using Meep2.Daemon.Standby;
using Meep2.Modules;
using Meep2.Runtime;

namespace Meep2.Daemon.Merge;

/// <summary>
/// Pulls one other member's state of one merged pipeline and merges it in here (merging.md, Q590): connects to the
/// member's <c>@merge</c> inbox, takes its whole state, then each frame as it's written, and connects again whenever
/// the link drops, which brings the whole state again. It does the same when the pipeline's text changes here, as the
/// member's modules are numbered by the text both ran when it joined.
/// </summary>
internal sealed class MergePuller : IAsyncDisposable
{
    private readonly MergeHost _host;
    private readonly MergedPipeline _pipeline;
    private readonly CancellationTokenSource _stop = new();
    private Task _running = Task.CompletedTask;
    private long _heardTicks;
    private long _merged;

    public MergePuller(MergeHost host, MergedPipeline pipeline, string group, string member, string address, string key)
    {
        _host = host;
        Started = host.Options.Clock.GetUtcNow();
        _pipeline = pipeline;
        Group = group;
        Member = member;
        Address = address;
        Key = key;
    }

    public string Group { get; }

    /// <summary>The member pulled from.</summary>
    public string Member { get; }

    public string Address { get; }

    public string Key { get; }

    /// <summary>Whether it's connected and has taken the member's whole state.</summary>
    public bool Connected { get; private set; }

    /// <summary>When it started pulling from the member.</summary>
    public DateTimeOffset Started { get; }

    /// <summary>When the member was last heard from, if it has been.</summary>
    public DateTimeOffset? Heard
    {
        get
        {
            var ticks = Interlocked.Read(ref _heardTicks);
            return ticks == 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero);
        }
    }

    /// <summary>How many entries from the member have been merged here.</summary>
    public long Merged => Interlocked.Read(ref _merged);

    /// <summary>Why it isn't merging now, for people; null while it is.</summary>
    public string? Problem { get; private set; }

    public void Start() => _running = Task.Run(RunAsync);

    private Action<string> Log => _host.Options.Log;

    private void HeardNow() => Interlocked.Exchange(ref _heardTicks, _host.Options.Clock.GetUtcNow().UtcTicks);

    private async Task RunAsync()
    {
        var token = _stop.Token;
        var wait = TimeSpan.FromMilliseconds(250);
        while (!token.IsCancellationRequested)
        {
            string? why;
            try
            {
                why = await PullAsync(token).ConfigureAwait(false);
                if (Connected)
                    wait = TimeSpan.FromMilliseconds(250);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
#pragma warning disable CA1031 // whatever goes wrong with one connection, it's tried again
            catch (Exception exception)
#pragma warning restore CA1031
            {
                why = $"can't merge with {Name}: {exception.Message}";
            }
            Connected = false;
            if (why is not null && why != Problem)
                Log($"[{_pipeline.Name}] {why}");
            Problem = why;
            try
            {
                await _host.ChangedOrAsync(wait, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            wait = TimeSpan.FromMilliseconds(Math.Min(5000, wait.TotalMilliseconds * 2));
        }
    }

    private string Name => StandbyHost.NameOf(_host.Raft.Leadership, Member);

    // One connection: the whole state, then frames, until the member stops serving or the link drops. Returns why it
    // ended, when that's worth saying.
    private async Task<string?> PullAsync(CancellationToken token)
    {
        // The member sends something at least every heartbeat, so a link quiet for merge-away is given up and made
        // again, as is a connection that never answers.
        using var quiet = CancellationTokenSource.CreateLinkedTokenSource(token);
        quiet.CancelAfter(_host.Options.Away);
        try
        {
            return await PullAsync(quiet).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (quiet.IsCancellationRequested && !token.IsCancellationRequested)
        {
            return $"heard nothing from {Name} for {Meep2.Shared.DurationText.Write(_host.Options.Away)}, so connecting again";
        }
    }

    private async Task<string?> PullAsync(CancellationTokenSource quiet)
    {
        var token = quiet.Token;
        var at = AddressOf(Address);
        await using var link = await MeepLink.ConnectAsync(at, _host.Options.Trust, _host.Options.DaemonId, _host.Options.Clock, StandbyHost.MaxBytes, token).ConfigureAwait(false);
        if (link.Daemon is { } daemon && daemon != Member)
            throw new InvalidOperationException($"{at.Host} is daemon {daemon}, not {Member}.");
        if (Key.Length > 0 && link.PeerKey != Key)
            throw new InvalidOperationException($"{at.Host} proved itself with {link.PeerKey}, not the member's key, {Key}.");
        var text = _pipeline.TextHash;
        var changed = $"the pipeline's text changed here, so joining {Name} again";
        await link.SendAsync([new StandbyFrame(Group, _pipeline.Name, 0, StandbyFrameKind.Follow, StandbyWire.Text(text))], token).ConfigureAwait(false);

        var parts = new List<ReadOnlyMemory<byte>>();
        var expect = 0;
        await foreach (var received in link.ReceiveAsync(token).ConfigureAwait(false))
        {
            quiet.CancelAfter(_host.Options.Away);
            if (_pipeline.TextHash != text)
                return changed; // seen within a heartbeat, though the member has nothing new to send
            switch (received)
            {
                case CloseFrame close:
                    return $"{Name} closed: {close.Why}";

                case StandbyFrame { Kind: StandbyFrameKind.NotActive } not:
                    return $"not merging with {Name}: {StandbyWire.ReadText(not.Body)}";

                case StandbyFrame { Kind: StandbyFrameKind.Snapshot } snapshot:
                    var (index, last, _, containers) = StandbyWire.ReadSnapshotPart(snapshot.Body);
                    if (index != expect)
                        return $"{Name}'s whole state came out of order ({index} after {expect - 1})";
                    expect++;
                    parts.AddRange(containers.Select(c => (ReadOnlyMemory<byte>)c));
                    if (!last)
                        break;
                    HeardNow();
                    if (await _pipeline.MergeAsync(parts, whole: true, text).ConfigureAwait(false) is not { } all)
                        return changed;
                    Interlocked.Add(ref _merged, all);
                    (parts, expect) = ([], 0);
                    if (!Connected)
                    {
                        Connected = true;
                        if (Problem is not null)
                            Log($"[{_pipeline.Name}] merging with {Name} again");
                        Problem = null;
                    }
                    break;

                case StandbyFrame { Kind: StandbyFrameKind.Frame } state:
                    HeardNow();
                    var (_, payload) = StandbyWire.ReadFrame(state.Body);
                    var frame = StateFrames.Decode(payload);
                    if (await _pipeline.MergeAsync(frame.Changes, whole: false, text).ConfigureAwait(false) is not { } some)
                        return changed;
                    Interlocked.Add(ref _merged, some);
                    break;

                case StandbyFrame { Kind: StandbyFrameKind.Ack }:
                    HeardNow();
                    break;
            }
            quiet.CancelAfter(_host.Options.Away); // merging may take a while, on a small machine
        }
        return $"{Name} hung up";
    }

    /// <summary>The address of a member's <c>@merge</c> inbox, from its address in the group.</summary>
    /// <exception cref="FormatException">It isn't one.</exception>
    public static MeepAddress AddressOf(string text)
    {
        var standby = StandbyFollower.AddressOf(text);
        return standby with { Inbox = MergeHost.Inbox };
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        await _running.ConfigureAwait(false);
        _stop.Dispose();
    }
}
