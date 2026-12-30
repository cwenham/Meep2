using Meep2.Runtime.Verifying;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;

namespace Meep2.Runtime.Internal;

/// <summary>A source (fountainhead), running on its own task until it finishes or is stopped.</summary>
internal sealed class SourceNode : Node
{
    private readonly SourceContext _context;
    private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _changing = new();
    private ASource? _module;
    private CancellationTokenSource? _instance;
    private NodeSpec? _restartWith;
    private int _finished;
    private int _starting;
    private PermissionName[] _needed = [];

    public SourceNode(Pipeline pipeline, NodeSpec spec)
        : base(pipeline, spec) => _context = new SourceContext(this);

    /// <summary>
    /// Makes the source, unless it needs permissions (<c>@permission</c>, or its verb's
    /// <see cref="RequiresPermissionAttribute"/>) that the pipeline's own credential doesn't hold: the pipeline must hold
    /// them for the source to start (Q252, Q290).
    /// </summary>
    /// <exception cref="InvalidOperationException">It needs a permission the pipeline doesn't hold.</exception>
    public override void CreateModule()
    {
        var module = (ASource)CreateInstance(Spec.Inflections[0]);
        var needed = Spec.Options.Permissions.Union(RequiresPermissionAttribute.Of(module.GetType())).ToArray();
        if (needed.FirstOrDefault(name => !MeepPermissions.IsReserved(name.Name)) is { } others)
        {
            // A pipeline's own credential holds only Meep's permissions, so no source can start needing another.
            _ = DisposeInstanceAsync(module, $"{Info} couldn't be disposed");
            throw new InvalidOperationException(
                $"{Info} can't start: it needs {others}, which the pipeline must hold for its sources to start, and a pipeline's own credential holds only Meep's own permissions (meep.…). " +
                $"Gate the module under it with @permission={others} instead, so each message is checked.");
        }
        if (StartRefusal(needed) is { } refusal)
        {
            _ = DisposeInstanceAsync(module, $"{Info} couldn't be disposed");
            throw new InvalidOperationException(
                $"{Info} can't start: it needs {string.Join(" and ", refusal.Needed)}, which the pipeline must hold for its sources to start. {string.Join(" ", refusal.Reasons)}");
        }
        _needed = needed;
        _module = module;
    }

    // Why the pipeline's own credential doesn't pass the source's gate, if it has one, or null.
    private Refusal? StartRefusal(PermissionName[] needed) =>
        needed.Length == 0 ? null : new Gate(Pipeline.Gates, needed, ProofSet.Of(Spec.Options.Proofs)).Check(Pipeline.Credential);

    /// <summary>
    /// Checks again, after the trust store or the pipeline's options changed, what the source needed to start and what
    /// its running instance checked the pipeline's own credential for, such as a Listen's address (Q319). If any no
    /// longer holds, the source is refused as it would have been at the start: a <see cref="PermissionDenied"/>, a
    /// notice, and it stops.
    /// </summary>
    public void CheckAgain()
    {
        if (Volatile.Read(ref _finished) != 0 || IsRemoved)
            return;
        PermissionDeniedException? denied;
        if (StartRefusal(_needed) is { } refusal)
            denied = new PermissionDeniedException(refusal.Needed[0], refusal.Reasons[0]);
        else
            denied = _context.FirstNoLongerHeld();
        if (denied is null)
            return;
        lock (_changing)
        {
            if (_revoked || Volatile.Read(ref _finished) != 0)
                return;
            _revoked = true;
            _restartWith = null;
        }
        Deny(denied, "no longer holds");
        lock (_changing)
            _instance?.Cancel();
    }

    private bool _revoked;

    // Refuses the source: counted, a span, a PermissionDenied from it, and a notice.
    private void Deny(PermissionDeniedException denied, string holds)
    {
        Counters.Denied();
        var refusal = new Refusal([denied.Needed], [denied.Reason]);
        var denial = new PermissionDenied(Info, refusal.Needed, refusal.Reasons);
        if (Tracing.IsOn)
            Tracing.Denied(this, Info, Pipeline.Credential, refusal, denial);
        _context.EmitDenial(denial);
        Pipeline.Notify($"{Info} stopped, as the pipeline {holds} {denied.Needed}: {denied.Reason}");
    }

    public override IEnumerable<AModule> Instances => _module is { } module ? [module] : [];

    /// <summary>
    /// Starts the source on a task of its own. The pipeline counts as busy until the source has started (its
    /// <c>RunAsync</c> has reached its first wait), so a replay doesn't move the clock on before the source has set
    /// its timers by it (<see cref="Pipeline.WhenQuietAsync"/>).
    /// </summary>
    public void Start(CancellationToken cancellationToken)
    {
        Volatile.Write(ref _starting, 1);
        Pipeline.Busy();
        _ = Task.Run(() => RunAsync(cancellationToken));
    }

    // The source has started, or won't: it no longer keeps the pipeline busy.
    private void Started()
    {
        if (Interlocked.Exchange(ref _starting, 0) != 0)
            Pipeline.NotBusy();
    }

    /// <summary>Treats the source as finished even if it's still running, because the pipeline gave up waiting.</summary>
    public void Abandon() => Finish();

    public override ValueTask DisposeModuleAsync() =>
        DisposeInstanceAsync(_module, $"{Info} couldn't be disposed");

    /// <summary>Takes the source out of the running pipeline: it's stopped, and disposed once it has.</summary>
    public async Task RemoveAsync()
    {
        lock (_changing)
        {
            IsRemoved = true;
            _restartWith = null;
            _instance?.Cancel();
        }
        await _ended.Task.ConfigureAwait(false);
        KeepLastState();
        Taps.CloseAll();
        await DisposeModuleAsync().ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// A source that takes new parameters is asked while it runs. One that doesn't is stopped, and started again
    /// with them.
    /// </remarks>
    public override Task<bool> UpdateAsync(NodeSpec next, bool reconfigure)
    {
        lock (_changing)
        {
            var old = Spec.Inflections[0];
            var running = _module;
            if (!reconfigure || (running is not null && TryReconfigure(running, old, next.Inflections[0])))
            {
                Spec = next;
                return Task.FromResult(true);
            }
            if (_finished != 0 || running is null)
            {
                Spec = next; // it isn't running, so the new parameters wait for a restart that won't come
                return Task.FromResult(false);
            }
            _restartWith = next;
            _instance?.Cancel();
            return Task.FromResult(false);
        }
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        var failuresInARow = 0;
        try
        {
            while (true)
            {
                CancellationToken token;
                lock (_changing)
                {
                    if (IsRemoved)
                        return;
                    if (_revoked)
                        return;
                    _instance?.Dispose();
                    _instance = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    token = _instance.Token;
                }
                _context.ForgetChecks();
                try
                {
                    var running = _module!.Run(_context, token);
                    Started();
                    await running.ConfigureAwait(false);
                    if (!token.IsCancellationRequested || cancellationToken.IsCancellationRequested || IsRemoved)
                        return; // it finished, or stopped as asked
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    if (cancellationToken.IsCancellationRequested || IsRemoved)
                        return; // stopped, as asked
                }
                catch (PermissionDeniedException denied)
                {
                    // The source checked what it's about to touch against the pipeline's own credential
                    // (ModuleContext.DemandFile, DemandEndpoint) and it isn't held: a refusal, not a fault, so it isn't
                    // restarted, as it would only be refused again.
                    Deny(denied, "doesn't hold");
                    return;
                }
                catch (Exception exception)
                {
                    Counters.Failed();
                    _context.EmitFailure(exception);

                    // Q79: restart after a delay, until the source fails too often in a row without emitting anything.
                    failuresInARow = _context.TakeEmitted() ? 1 : failuresInARow + 1;
                    if (Policy.RestartSources is not { } restart)
                        return;
                    if (failuresInARow >= restart.FailuresInARow)
                    {
                        Pipeline.Notify($"Gave up on {Info}: it failed {failuresInARow} times in a row without emitting anything else.");
                        return;
                    }
                    if (!await RestartAsync(restart.Delay, cancellationToken).ConfigureAwait(false))
                        return;
                    continue;
                }

                // A change stopped this instance to give the source new parameters.
                if (!await SwapAsync().ConfigureAwait(false))
                    return;
            }
        }
        finally
        {
            Started();
            Finish();
        }
    }

    // A change stopped the running instance to give it new parameters: replace it with one made with them.
    private async Task<bool> SwapAsync()
    {
        NodeSpec next;
        lock (_changing)
        {
            if (_restartWith is null)
                return false;
            next = _restartWith;
            _restartWith = null;
        }
        var old = _module;
        try
        {
            _module = (ASource)CreateInstance(next.Inflections[0]);
            Spec = next;
        }
        catch (Exception exception)
        {
            // The old instance can't be resumed once stopped, so the source ends.
            Pipeline.ReportFault(next.Info, $"{next.Info} couldn't be made with its new parameters, so it has stopped", exception);
            return false;
        }
        await DisposeInstanceAsync(old, $"{Info} couldn't be disposed after its parameters changed").ConfigureAwait(false);
        return true;
    }

    // Waits, then replaces the source with a fresh one. Returns false if the pipeline stopped meanwhile, or the
    // source couldn't be made again.
    private async Task<bool> RestartAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        await DisposeInstanceAsync(_module, $"{Info} couldn't be disposed after it failed").ConfigureAwait(false);
        _module = null;
        try
        {
            await Task.Delay(delay, Pipeline.Options.Time, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        try
        {
            _module = (ASource)CreateInstance(Spec.Inflections[0]);
            Counters.Restarted();
            return true;
        }
        catch (Exception exception)
        {
            Pipeline.ReportFault(Info, $"{Info} couldn't be restarted", exception);
            return false;
        }
    }

    private void Finish()
    {
        if (Interlocked.Exchange(ref _finished, 1) != 0)
            return;
        lock (_changing)
        {
            _instance?.Dispose();
            _instance = null;
        }
        _context.Close();
        _ended.TrySetResult();
        Pipeline.ReleaseSource();
    }
}
