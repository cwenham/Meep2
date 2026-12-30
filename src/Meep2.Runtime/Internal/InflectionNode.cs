using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using Meep2.Runtime.Verifying;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Secrets;
using Meep2.SDK.Security;
using Meep2.Shared;

namespace Meep2.Runtime.Internal;

/// <summary>
/// A module that handles messages: a buffer that drops its oldest message when full, and a loop that hands one
/// message at a time to the inflection that takes it.
/// </summary>
internal sealed class InflectionNode : Node
{
    // What the loop is doing, so a change can be applied between two messages (goal 4).
    private const int Busy = 0;
    private const int Waiting = 1;
    private const int Changing = 2;

    private readonly Channel<Arrival> _buffer;
    private readonly InflectionContext _context;
    private volatile TypeCheck? _handlesType;
    private readonly Slot[] _slots;
    private readonly ConcurrentDictionary<Type, Route> _routes = new();
    private int _phase = Busy;

    // Work to do between two messages: changes to the module, and flushes of what it keeps.
    private readonly ConcurrentQueue<Job> _jobs = new();
    private int _jobCount;
    private LongTimer? _flushTimer;
    private readonly Queue<long> _failures = new();

    // Reasons inflections gave for refusing the message being routed. Only the loop uses it, and it's only turned
    // into text if every inflection refuses, so routing doesn't allocate.
    private readonly List<(InflectionSpec Inflection, string Reason)> _refusals = [];
    private volatile Route? _lastRoute;
    private CancellationTokenSource? _expiry;
    private CancellationTokenRegistration _expiryLink;
    private volatile bool _stopped;
    private volatile Sensitivity _highestTaken = Sensitivity.Benign; // only the loop raises it, once it has started

    public InflectionNode(Pipeline pipeline, NodeSpec spec, int bufferSize)
        : base(pipeline, spec)
    {
        if (bufferSize < 1)
            throw new ArgumentOutOfRangeException(nameof(bufferSize), bufferSize, $"{spec.Info} needs room for at least one message.");

        // Below a replay, a full buffer holds what comes, and the modules above wait for room instead (Q447). It isn't
        // made for a single reader, though it has one, since that kind can't count what it holds.
        Lossless = spec.Options.Lossless;
        _buffer = Lossless
            ? Channel.CreateUnbounded<Arrival>(new UnboundedChannelOptions { SingleReader = false, SingleWriter = false })
            : Channel.CreateBounded<Arrival>(
                new BoundedChannelOptions(bufferSize)
                {
                    FullMode = BoundedChannelFullMode.DropOldest,
                    SingleReader = true,
                    SingleWriter = false,
                },
                OnDropped);
        Capacity = bufferSize;
        _context = new InflectionContext(this);
        _slots = [.. spec.Inflections.Select(inflection => new Slot(inflection))];
        if (spec.Options.HandlesType is { } handlesType)
            _handlesType = new TypeCheck(handlesType);
    }

    public override Sensitivity HighestTaken => _highestTaken;

    protected override void Remembers(Sensitivity level) => _highestTaken = SensitivityLevels.Highest(_highestTaken, level);

    /// <summary>The identities of the module's inflections, which the messages they emit record.</summary>
    public IEnumerable<ModuleInfo> InflectionInfos => _slots.Select(slot => slot.Spec.Info);

    /// <summary>Whether messages pass straight on downstream while the module handles them separately.</summary>
    public bool IsPassthrough { get; private set; }

    /// <summary>Whether the error policy has stopped this module and its branch.</summary>
    public bool IsStopped => _stopped;

    public override long Queued => _buffer.Reader.Count;

    /// <summary>How many messages its buffer holds: for a <see cref="Lossless"/> one, how many before the modules above it wait.</summary>
    public int Capacity { get; }

    /// <summary>Whether its buffer never drops, as below a replay (<see cref="NodeOptions.Lossless"/>, Q447).</summary>
    public bool Lossless { get; }

    /// <summary>Whether its buffer is full: a source that waits for room waits for less than this.</summary>
    public bool IsFull => _buffer.Reader.Count >= Capacity;

    /// <summary>
    /// Whether a message needs permissions to reach the module: it has <c>@permission</c>, or one of its inflections
    /// requires one (<see cref="RequiresPermissionAttribute"/>). Messages reach other modules without a look at their
    /// family.
    /// </summary>
    public bool IsGated { get; private set; }

    /// <summary>
    /// The gate a message of this type passes through to reach the module, or null if it needs nothing: the module's
    /// <c>@permission</c>s, and what each inflection that takes the type requires, since which one handles it may only
    /// be decided later.
    /// </summary>
    public Gate? GateFor(Message message) => RouteOf(message.GetType()).Gate;

    /// <summary>Whether any of the module's inflections can handle this message's type.</summary>
    public bool Accepts(Message message) => RouteFor(message.GetType()).Length > 0;

    /// <summary>
    /// Whether the pipeline wants this module to receive messages of this type (<see cref="NodeOptions.HandlesType"/>).
    /// If not, they skip it.
    /// </summary>
    public bool Handles(Message message) => _handlesType is null || _handlesType.Check(message.GetType());

    /// <summary>Whether a message has expired, so this module shouldn't take it. Errors don't expire, so they're always reported.</summary>
    public bool HasExpiredFor(Message message) =>
        message.ExpiresTimestamp != 0
        && !Options.AcceptExpired
        && message is not ErrorMessage
        && Pipeline.Options.Time.GetTimestamp() >= message.ExpiresOn(Pipeline.Options.Time);

    public override IEnumerable<AModule> Instances =>
        [.. _slots.Select(slot => slot.Module).OfType<AModule>()];

    /// <summary>
    /// Makes the module's inflections, unless it runs scripts in a language the pipeline's own credential doesn't hold
    /// <c>meep.scripts.run</c> for (scripts.md, gate 1). Each message is checked as well, at the module's gate; this
    /// refuses at the start what every message would be refused for.
    /// </summary>
    /// <exception cref="InvalidOperationException">It runs scripts the pipeline may not run.</exception>
    public override void CreateModule()
    {
        if (ScriptRefusal() is { } refusal)
        {
            throw new InvalidOperationException(
                $"{Info} can't start: it runs scripts, which needs {string.Join(" and ", refusal.Needed)}, and the pipeline doesn't hold it. {string.Join(" ", refusal.Reasons)}");
        }
        foreach (var slot in _slots)
            slot.Module = Create(slot);
        IsPassthrough = _slots[0].Module!.IsPassthrough;
        if (_slots.Any(slot => slot.Module!.IsPassthrough != IsPassthrough))
            throw new InvalidOperationException($"{Info}'s inflections don't agree on whether they're passthrough modules, so it can't route between them.");
        Router = _slots.Length == 1 ? _slots[0].Module as IRouteMessages : null;
        IsGated = Options.Permissions.Count > 0 || _slots.Any(slot => slot.Requires.Length > 0);
        _routes.Clear();
        _lastRoute = null;
    }

    // Why the pipeline's own credential doesn't hold meep.scripts.run for the scripts the module runs, or null.
    private Refusal? ScriptRefusal()
    {
        var scripts = Options.Permissions.Where(p => p.Name == MeepPermissions.ScriptsRun).ToArray();
        return scripts.Length == 0 ? null : new Gate(Pipeline.Gates, scripts).Check(Pipeline.Credential);
    }

    /// <summary>
    /// The module, if it sends each message down one copy of the branch below it, as Distribute does. Such a module
    /// doesn't handle messages itself: they're routed as they're delivered to it.
    /// </summary>
    public IRouteMessages? Router { get; private set; }

    /// <summary>Whether the module keeps messages that came since it was last flushed as the pipeline finishes.</summary>
    public bool NeedsLastFlush => _context.NeedsLastFlush;

    /// <summary>Claims the flush <see cref="NeedsLastFlush"/> asks for. False if it no longer does.</summary>
    public bool TakeLastFlush() => _context.TakeLastFlush();

    /// <summary>Whether the module keeps a message that carries a lease, which its source may be waiting for.</summary>
    public bool KeepsLeased => _context.KeepsLeased;

    /// <summary>Starts the loop that handles messages.</summary>
    public Task Start()
    {
        // Held until its instances have started, so a pipeline whose sources finish at once can't halt before a module
        // that holds it open as it starts, as Watch does, has had the chance.
        var held = Pipeline.TryHold();
        Loop = Task.Run(RunLoopAsync);
        _ = StartAsync();
        return Loop;

        async Task StartAsync()
        {
            try
            {
                await RunBetweenMessagesAsync(StartInstancesAsync).ConfigureAwait(false);
            }
            finally
            {
                if (held)
                    Pipeline.ReleaseHold();
            }
        }
    }

    // Starts each instance not yet started (AInflection.StartAsync), between messages.
    private async ValueTask StartInstancesAsync()
    {
        foreach (var slot in _slots)
            await StartInstanceAsync(slot).ConfigureAwait(false);
    }

    private async ValueTask StartInstanceAsync(Slot slot)
    {
        if (slot.Module is not { } module || slot.Broken || ReferenceEquals(slot.Started, module))
            return;
        slot.Started = module;
        _context.Starting(slot.Spec.Info);
        try
        {
            await module.StartAsync(_context, Pipeline.StoppingToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !Pipeline.StoppingToken.IsCancellationRequested)
        {
            Counters.Failed();
            Pipeline.ReportFault(slot.Spec.Info, $"{Describe(slot.Spec.Info)} couldn't start", exception);
        }
    }

    /// <summary>The loop that handles messages, once started. It ends once the buffer is completed and empty.</summary>
    public Task Loop { get; private set; } = Task.CompletedTask;

    /// <summary>Stops taking messages. The loop ends once the buffer is empty.</summary>
    public void Complete() => _buffer.Writer.TryComplete();

    /// <summary>
    /// Takes the module out of the running pipeline: it stops taking messages, handles those in its buffer, then its
    /// instances are disposed.
    /// </summary>
    public async Task RemoveAsync()
    {
        IsRemoved = true;
        Complete();
        await Loop.ConfigureAwait(false);
        KeepLastState();
        Taps.CloseAll();
        await DisposeModuleAsync().ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public override async Task<bool> UpdateAsync(NodeSpec next, bool reconfigure)
    {
        var keptAll = false;
        await RunBetweenMessagesAsync(async () => keptAll = await ApplyAsync(new Change(next, reconfigure)).ConfigureAwait(false)).ConfigureAwait(false);
        return keptAll;
    }

    /// <summary>
    /// Asks the module to emit what it can of the messages it keeps (<see cref="AInflection.FlushAsync"/>), between
    /// messages, and completes once it has.
    /// </summary>
    /// <param name="finishing">Whether it's because nothing else is left for the pipeline to do.</param>
    public Task FlushAsync(bool finishing) => RunBetweenMessagesAsync(() => FlushModuleAsync(finishing));

    /// <summary>Runs <paramref name="work"/> on the module's turn, between messages, as the state store does to take what changed.</summary>
    public Task OnTurnAsync(Func<ValueTask> work) => RunBetweenMessagesAsync(work);

    /// <summary>Flushes the module after a while, as it asked (<see cref="ModuleContext.FlushAfter"/>). A later request replaces an earlier one.</summary>
    public void FlushAfter(TimeSpan delay)
    {
        var timer = new LongTimer(Pipeline.Options.Time, delay, () =>
        {
            // A pipeline that has halted has nothing left to flush into.
            if (Pipeline.TryHold())
            {
                Pipeline.Busy();
                _ = FlushAsync(finishing: false).ContinueWith(_ =>
                {
                    Pipeline.NotBusy();
                    Pipeline.ReleaseHold();
                }, TaskScheduler.Default);
            }
        });
        Interlocked.Exchange(ref _flushTimer, timer)?.Dispose();
        timer.Start();
    }

    /// <summary>Lets go of every message the module keeps, as the pipeline halts or gives up.</summary>
    public void AbandonKept() => _context.AbandonKept();

    /// <summary>
    /// Lets go of the messages with leases that the module still keeps after its last flush, as the pipeline stops, so
    /// the sources waiting for those leases can finish. Does nothing if a last flush is still to come.
    /// </summary>
    public void AbandonLeased() => _context.AbandonLeased();

    // Runs work between two messages, or at once if the loop is waiting for messages, and completes once it has run.
    // Nothing polls (P2): whoever holds the module runs what's queued before letting go, then looks again.
    private async Task RunBetweenMessagesAsync(Func<ValueTask> work)
    {
        var job = new Job(work);
        _jobs.Enqueue(job);
        Interlocked.Increment(ref _jobCount);
        await RunJobsIfWaitingAsync().ConfigureAwait(false);
        await job.Done.Task.ConfigureAwait(false);
    }

    // Runs what's queued if the loop is waiting for messages, and nobody else is running it, then looks again after
    // letting go. Taking and letting go of the module are full fences, as is counting a job, so whoever lets go last
    // sees every job counted before it did, and a job is never left queued with nobody to run it.
    private async ValueTask RunJobsIfWaitingAsync()
    {
        while (Volatile.Read(ref _jobCount) != 0 && Interlocked.CompareExchange(ref _phase, Changing, Waiting) == Waiting)
        {
            try
            {
                await RunJobsAsync().ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Exchange(ref _phase, Waiting);
            }
        }
    }

    // Runs what's waiting, on whichever thread holds the module: the loop, or a caller while the loop waits.
    private async ValueTask RunJobsAsync()
    {
        while (_jobs.TryDequeue(out var job))
        {
            Interlocked.Decrement(ref _jobCount);
            try
            {
                await job.Work().ConfigureAwait(false);
                job.Done.TrySetResult();
            }
            catch (Exception exception)
            {
                job.Done.TrySetException(exception);
            }
        }
    }

    private async ValueTask FlushModuleAsync(bool finishing)
    {
        _context.BeginFlush(finishing);
        try
        {
            foreach (var slot in _slots)
            {
                if (slot.Module is { } module && !slot.Broken)
                    await module.FlushAsync(_context, Pipeline.AbortToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !Pipeline.AbortToken.IsCancellationRequested)
        {
            Counters.Failed();
            Pipeline.ReportFault(Info, $"{Info} couldn't flush the messages it kept", exception);
        }
        finally
        {
            _context.EndFlush();
        }
    }

    private async ValueTask<bool> ApplyAsync(Change change)
    {
        var keptAll = true;
        {
            var next = change.Spec;
            foreach (var slot in _slots)
            {
                var spec = next.Inflections.First(i => i.Info.Inflection == slot.Spec.Info.Inflection);
                if (change.Reconfigure && slot.Module is { } module && !slot.Broken && !TryReconfigure(module, slot.Spec, spec))
                {
                    keptAll = false;
                    var old = slot.Spec;
                    slot.Spec = spec;
                    try
                    {
                        slot.Module = Create(slot);
                        await DisposeInstanceAsync(module, $"{Describe(old.Info)} couldn't be disposed after its parameters changed").ConfigureAwait(false);
                        await StartInstanceAsync(slot).ConfigureAwait(false);
                    }
                    catch (Exception exception)
                    {
                        // The old instance carries on, with the old parameters.
                        slot.Spec = old;
                        Pipeline.ReportFault(spec.Info, $"{Describe(spec.Info)} couldn't be made with its new parameters, so it carries on with the old ones", exception);
                        continue;
                    }
                }
                else if (change.Reconfigure && slot.Broken)
                {
                    // New parameters may let a module that couldn't be restarted be made again.
                    var old = slot.Spec;
                    slot.Spec = spec;
                    try
                    {
                        slot.Module = Create(slot);
                        slot.Broken = false;
                        await StartInstanceAsync(slot).ConfigureAwait(false);
                    }
                    catch (Exception exception)
                    {
                        slot.Spec = old;
                        Pipeline.ReportFault(spec.Info, $"{Describe(spec.Info)} still couldn't be made", exception);
                        continue;
                    }
                    keptAll = false;
                }
                slot.Spec = spec;
            }
            Spec = next;
            _handlesType = next.Options.HandlesType is { } handlesType ? new TypeCheck(handlesType) : null;
            IsGated = next.Options.Permissions.Count > 0 || _slots.Any(slot => slot.Requires.Length > 0);
            _routes.Clear();
            _lastRoute = null;
        }
        return keptAll;
    }

    /// <summary>Puts a message in the buffer, dropping the oldest if it's full, unless it's <see cref="Lossless"/>.</summary>
    /// <param name="input">Which of the module's inputs it came in on, counting from 1; 0 for a message sent in as a test.</param>
    public void Enqueue(Message message, int input)
    {
        Counters.Received();
        Pipeline.AddRef(message);
        if (!_buffer.Writer.TryWrite(new Arrival(message, input)))
        {
            Settle(message, "the pipeline stopped before it could send it");
            Pipeline.Release(message, MessageOutcome.Abandoned); // the pipeline is stopping
        }
    }

    /// <summary>
    /// Settles this module's receipt on a message, if a Confirm below waits for it (Q685): confirmed when
    /// <paramref name="failure"/> is null, unless the module took the receipt to settle itself, and failed otherwise.
    /// The first to settle a receipt wins, so a failure here doesn't undo a confirm the module made already.
    /// </summary>
    private void Settle(Message message, string? failure)
    {
        if (!IsPassthrough || !Options.Receipted)
            return;
        foreach (var receipt in SendReceipt.Of(message))
        {
            if (!ReferenceEquals(receipt.Owner, this) || receipt.IsSettled)
                continue;
            if (failure is not null)
                receipt.Fail(failure);
            else if (!receipt.IsDeferred)
                receipt.Confirm();
            return;
        }
    }

    /// <summary>Stops the module and its branch: from now on, messages that reach it are dropped.</summary>
    public void Stop(string reason)
    {
        if (_stopped)
            return;
        _stopped = true;
        Pipeline.Notify($"Stopped {Info} and the branch below it, because {reason}. Messages that reach it are dropped from now on.");
    }

    public override async ValueTask DisposeModuleAsync()
    {
        Interlocked.Exchange(ref _flushTimer, null)?.Dispose();
        foreach (var slot in _slots)
            await DisposeInstanceAsync(slot.Module, $"{Describe(slot.Spec.Info)} couldn't be disposed").ConfigureAwait(false);
        DisposeExpiry();
    }

    // Whether each module below that never drops has room, so this one may handle another message (Q447). One that
    // leads back here is left out, as it would wait for this one in turn.
    private bool RoomBelow()
    {
        foreach (var below in Downstream)
        {
            if (below.Lossless && below.IsFull && !below.Reaches(this))
                return false;
        }
        return true;
    }

    // Waits on the real clock, as a replay's doesn't move while the pipeline is busy, until the modules below have room.
    private async ValueTask WaitForRoomBelowAsync(CancellationToken abort)
    {
        try
        {
            while (!RoomBelow())
                await Task.Delay(TimeSpan.FromMilliseconds(1), TimeProvider.System, abort).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (abort.IsCancellationRequested)
        {
            // The pipeline gave up waiting, and abandons what's left.
        }
    }

    /// <summary>
    /// For a module that emits many messages for one, as Extract does: waits until each module below has room for a
    /// few more, so emitting doesn't drop the oldest (extract.md, Q665). One that leads back here is left out, as it
    /// would wait for this one in turn.
    /// </summary>
    public async ValueTask WaitForRoomAsync(CancellationToken cancellationToken)
    {
        // Waits on the real clock, as a replay's doesn't move while the pipeline is busy.
        while (Downstream.Any(below => below.NearlyFull && !below.Reaches(this)))
            await Task.Delay(TimeSpan.FromMilliseconds(1), TimeProvider.System, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Whether its buffer has room for less than a quarter more, so a burst from above should wait.</summary>
    internal bool NearlyFull => Queued >= Math.Max(1, Capacity - Math.Max(1, Capacity / 4));

    // Whether a message from this module can come back to target, through the modules below it; or, for a Confirm's
    // receipts (Q685), whether target is below it.
    internal bool Reaches(InflectionNode target)
    {
        var seen = new HashSet<InflectionNode>();
        var next = new Stack<InflectionNode>([this]);
        while (next.TryPop(out var node))
        {
            if (ReferenceEquals(node, target))
                return true;
            if (!seen.Add(node))
                continue;
            foreach (var below in node.Downstream)
                next.Push(below);
        }
        return false;
    }

    /// <summary>The modules a message from any of these can reach. One of them is among those if it's below another, or in a loop.</summary>
    internal static HashSet<InflectionNode> Below(IEnumerable<InflectionNode> nodes)
    {
        var below = new HashSet<InflectionNode>();
        var next = new Stack<InflectionNode>(nodes.SelectMany(node => node.Downstream));
        while (next.TryPop(out var node))
        {
            if (!below.Add(node))
                continue;
            foreach (var target in node.Downstream)
                next.Push(target);
        }
        return below;
    }

    private void OnDropped(Arrival arrival)
    {
        Settle(arrival.Message, "it was dropped from a full buffer before it could be sent");
        Counters.Dropped();
        Pipeline.Release(arrival.Message, MessageOutcome.Dropped);
    }

    private AInflection Create(Slot slot)
    {
        var module = (AInflection)CreateInstance(slot.Spec);
        var input = module.InputType;
        if (!input.IsInterface && !typeof(Message).IsAssignableFrom(input))
        {
            throw new InvalidOperationException(
                $"{Describe(slot.Spec.Info)} handles {input.Name}, which is neither a message type nor an interface, so it would never receive anything.");
        }
        slot.InputType = input;
        slot.Requires = [.. RequiresPermissionAttribute.Of(module.ModuleType)];
        slot.DefaultProofs = [.. DefaultProofAttribute.Of(module.ModuleType)];
        slot.Exit = Exit.Undeclared(module.ModuleType);
        return module;
    }

    // The inflections that take a type, closest fit first (Q20). The route for each type is remembered, and the last
    // one used is kept to hand, so messages of alternating types don't allocate.
    private Slot[] RouteFor(Type type) => RouteOf(type).Slots;

    private Route RouteOf(Type type)
    {
        var last = _lastRoute;
        if (last is not null && last.Type == type)
            return last;
        var route = _routes.GetOrAdd(type, static (messageType, node) => node.NewRoute(messageType), this);
        _lastRoute = route;
        return route;
    }

    // A type's route: its inflections in order, and the gate a message of the type passes through, if any.
    private Route NewRoute(Type messageType)
    {
        var slots = Order(_slots, messageType);
        var needed = new List<PermissionName>(Options.Permissions);
        foreach (var slot in slots.Length > 0 ? slots : _slots)
        {
            foreach (var permission in slot.Requires)
            {
                if (!needed.Contains(permission))
                    needed.Add(permission);
            }
        }
        return new Route(messageType, slots, needed.Count == 0 ? null : new Gate(Pipeline.Gates, [.. needed], ProofsFor(slots.Length > 0 ? slots : _slots)));
    }

    /// <summary>
    /// The kinds of proof the module's gate and its own checks need: the line's <c>@proof</c>, or else what its
    /// inflections declare (<see cref="DefaultProofAttribute"/>), or any.
    /// </summary>
    internal ProofSet Proofs => ProofsFor(_slots);

    // The line's @proof, or the kinds any of these inflections declares, or any.
    private ProofSet ProofsFor(Slot[] slots)
    {
        if (Options.Proofs.Count > 0)
            return ProofSet.Of(Options.Proofs);
        var declared = slots.SelectMany(slot => slot.DefaultProofs).Distinct().ToList();
        return ProofSet.Of(declared);
    }

    private static Slot[] Order(Slot[] slots, Type messageType) =>
        [.. slots
            .Select(slot => (Slot: slot, Rank: InflectionOrder.Rank(messageType, slot.InputType)))
            .Where(candidate => candidate.Rank is not null)
            .OrderBy(candidate => candidate.Rank)
            .Select(candidate => candidate.Slot)];

    // Picks the inflection for a message: the closest fit by type whose parameters take it.
    private Slot? Choose(Message message, out string refusals)
    {
        refusals = "";
        var route = RouteFor(message.GetType());
        if (route.Length > 0 && route[0].Spec.WhyNot is null)
            return route[0];

        _refusals.Clear();
        foreach (var slot in route)
        {
            if (slot.Spec.WhyNot is not { } whyNot)
                return slot;
            string? reason;
            try
            {
                reason = whyNot(message);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                reason = exception.Message;
            }
            if (reason is null)
                return slot;
            _refusals.Add((slot.Spec, reason));
        }
        refusals = _refusals.Count == 0
            ? "it has none for this type"
            : string.Join("; ", _refusals.Select(r => $"{r.Inflection.Info.Inflection ?? Info.Verb} {r.Reason}"));
        return null;
    }

    private async Task RunLoopAsync()
    {
        var reader = _buffer.Reader;
        var abort = Pipeline.AbortToken;
        while (true)
        {
            while (reader.TryRead(out var arrival))
            {
                var message = arrival.Message;
                if (message.Sensitivity > _highestTaken)
                    _highestTaken = message.Sensitivity;
                if (Volatile.Read(ref _jobCount) != 0)
                    await RunJobsAsync().ConfigureAwait(false);
                if (Pipeline.HasLossless && !RoomBelow())
                    await WaitForRoomBelowAsync(abort).ConfigureAwait(false);
                if (Pipeline.IsAborting)
                {
                    Settle(message, "the pipeline stopped before it could send it");
                    Pipeline.Release(message, MessageOutcome.Abandoned);
                    continue;
                }
                if (_stopped)
                {
                    Settle(message, "the module had been stopped by the error policy");
                    Counters.Dropped();
                    Pipeline.Release(message, MessageOutcome.Dropped);
                    continue;
                }
                if (HasExpiredFor(message))
                {
                    // It expired while it waited in the buffer.
                    Settle(message, "it expired before it could be sent");
                    Counters.Expired();
                    Pipeline.Release(message, MessageOutcome.Expired);
                    continue;
                }

                var slot = Choose(message, out var refusals);
                if (slot is null)
                {
                    // Parameters worked out for this message ruled out every inflection that takes its type (Q54).
                    Counters.Refused();
                    Settle(message, $"none of its inflections could take it: {refusals}");
                    Pipeline.Emit(this, Info, new ErrorMessage { Error = $"None of {Info}'s inflections can take this message: {refusals}." }, defaultParent: message);
                    Pipeline.Release(message, MessageOutcome.Completed);
                    continue;
                }
                if (slot.Broken)
                {
                    Settle(message, "the module is broken");
                    Counters.Dropped();
                    Pipeline.Release(message, MessageOutcome.Dropped);
                    continue;
                }

                // Handled inline rather than in a helper method, so awaiting doesn't allocate for each message.
                var cancellationToken = TokenFor(message, abort);
                var outcome = MessageOutcome.Completed;
                Exception? failure = null;
                string? refused = null;
                var span = Tracing.IsOn ? Tracing.StartHandling(this, slot.Spec.Info, message) : null;
                var started = Stopwatch.GetTimestamp();
                _context.Begin(message, slot.Spec.Info, arrival.Input);
                try
                {
                    // A module that doesn't say where it lets messages out doesn't ask whether they may go, so this does.
                    if (slot.Exit.Kind != ExitKind.None && message is not WouldHave)
                        _context.DemandClear(message, slot.Exit);
                    await slot.Module!.Handle(message, _context, cancellationToken).ConfigureAwait(false);
                    Counters.Handled();
                    if (message is ErrorMessage error && TookCareOf() && !ReferenceEquals(error.AnsweredBy, slot.Spec.Info) && !ReferenceEquals(error.LeftAloneBy, slot.Spec.Info))
                        error.MarkHandled();
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    if (abort.IsCancellationRequested)
                    {
                        outcome = MessageOutcome.Abandoned;
                    }
                    else
                    {
                        // The module stopped because the message expired, as it's free to (Q12).
                        outcome = MessageOutcome.Expired;
                        Counters.Expired();
                    }
                }
                catch (PermissionDeniedException denied)
                {
                    // The module's own check refused the message (ModuleContext.Demand): a refusal, not a fault, so
                    // the module isn't restarted and it doesn't count towards stopping its branch.
                    Counters.Denied();
                    refused = denied.Message;
                    var refusal = new Refusal([denied.Needed], [denied.Reason]);
                    var denial = new PermissionDenied(slot.Spec.Info, refusal.Needed, refusal.Reasons);
                    if (Tracing.IsOn)
                        Tracing.Denied(this, slot.Spec.Info, message, refusal, denial);
                    Pipeline.Emit(this, slot.Spec.Info, denial, defaultParent: message);
                }
                catch (NotClearedException notCleared)
                {
                    // The message is too sensitive to leave the pipeline here (ModuleContext.DemandClear): a guard doing
                    // its job, as a refusal is, so the module isn't restarted, and nothing was written or sent.
                    Counters.Denied();
                    refused = notCleared.Message;
                    Pipeline.Clearing.Refused(this, slot.Spec.Info, message, notCleared);
                }
                catch (SecretUnavailableException unavailable)
                {
                    // A secret it needs is missing, or the vault is locked or damaged: not the module's fault, and
                    // restarting it wouldn't bring the secret back, so it's an error in place of the message only.
                    failure = unavailable;
                    Counters.Failed();
                    _context.EmitFailure(message, unavailable);
                }
                catch (Exception exception)
                {
                    failure = exception;
                    Counters.Failed();
                    _context.EmitFailure(message, exception);
                    await RestartAsync(slot).ConfigureAwait(false);
                    CountTowardsStopping();
                }
                finally
                {
                    if (IsPassthrough && Options.Receipted)
                        Settle(message, Unsent(outcome, failure, refused, _context.ErrorWhileHandling));
                    _context.End();
                    ResetExpiry(cancellationToken);
                    var took = Stopwatch.GetTimestamp() - started;
                    Timing.Record(took);
                    if (Metrics.Duration.Enabled)
                        Metrics.RecordDuration(this, took);
                    if (span is not null)
                        Tracing.EndHandling(this, message, span, outcome, failure);
                    Pipeline.Release(message, outcome);
                }
            }

            // Nothing waiting: apply any change now, then let UpdateAsync apply them itself while the loop waits,
            // running any that came as it let go.
            if (Volatile.Read(ref _jobCount) != 0)
                await RunJobsAsync().ConfigureAwait(false);
            Interlocked.Exchange(ref _phase, Waiting);
            await RunJobsIfWaitingAsync().ConfigureAwait(false);
            var more = await reader.WaitToReadAsync().ConfigureAwait(false);
            while (Interlocked.CompareExchange(ref _phase, Busy, Waiting) != Waiting)
                await Task.Yield(); // a change is being applied
            if (!more)
                break;
        }
        Interlocked.Exchange(ref _phase, Waiting); // so a change that arrives after the loop has ended is applied at once
        await RunJobsIfWaitingAsync().ConfigureAwait(false);
    }

    // Why a passthrough module's work for a message didn't succeed, or null if it did, for its receipt (Q685).
    private static string? Unsent(MessageOutcome outcome, Exception? failure, string? refused, string? error) =>
        failure is not null ? failure.Message
        : refused is not null ? refused
        : outcome == MessageOutcome.Abandoned ? "the pipeline stopped before it could send it"
        : outcome == MessageOutcome.Expired ? "it expired before it could be sent"
        : error;

    // The token a module gets: cancelled when the pipeline gives up, and when the message expires (Q12). A module
    // with @accept-expired gets messages that may have expired already, so its token ignores expiry.
    private CancellationToken TokenFor(Message message, CancellationToken abort)
    {
        if (message.ExpiresTimestamp == 0 || Options.AcceptExpired)
            return abort;
        var clock = Pipeline.Options.Time;
        var remaining = clock.GetElapsedTime(clock.GetTimestamp(), message.ExpiresOn(clock));
        if (remaining >= LongTimer.Longest)
            return abort;
        if (_expiry is null)
        {
            if (ReferenceEquals(clock, TimeProvider.System))
            {
                _expiry = CancellationTokenSource.CreateLinkedTokenSource(abort);
            }
            else
            {
                // On the pipeline's own clock, as in a replay, the message expires when that clock says (Q388).
                _expiry = new CancellationTokenSource(Timeout.InfiniteTimeSpan, clock);
                _expiryLink = abort.UnsafeRegister(static source => ((CancellationTokenSource)source!).Cancel(), _expiry);
            }
        }
        _expiry.CancelAfter(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
        return _expiry.Token;
    }

    // Readies the expiry token for the next message. One that has fired can't be reused, so it's replaced next time.
    private void ResetExpiry(CancellationToken token)
    {
        if (_expiry is null || token != _expiry.Token)
            return;
        if (!_expiry.TryReset())
            DisposeExpiry();
    }

    private void DisposeExpiry()
    {
        _expiryLink.Dispose();
        _expiryLink = default;
        _expiry?.Dispose();
        _expiry = null;
    }

    // A module handles an error it takes in unless it passes that same error on to modules after it. A passthrough
    // module always passes its messages on, and an error only goes on if there's a module after this one, so the
    // last module in a branch handles any error it takes.
    private bool TookCareOf() =>
        !((IsPassthrough || _context.PassedOn) && Downstream.Length > 0);

    // After an inflection throws, replace it with a fresh one so the next message doesn't meet damaged state.
    private async ValueTask RestartAsync(Slot slot)
    {
        await DisposeInstanceAsync(slot.Module, $"{Describe(slot.Spec.Info)} couldn't be disposed after it failed").ConfigureAwait(false);
        try
        {
            slot.Module = Create(slot);
            Counters.Restarted();
            await StartInstanceAsync(slot).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            slot.Broken = true;
            Pipeline.ReportFault(slot.Spec.Info, $"{Describe(slot.Spec.Info)} couldn't be restarted, so it will drop every message it receives", exception);
        }
    }

    // Stops the module and its branch once it has thrown too often lately (stop-branch).
    private void CountTowardsStopping()
    {
        if (Policy.StopBranch is not { } limit)
            return;
        var now = Stopwatch.GetTimestamp();
        var window = (long)Math.Min(limit.Within.TotalSeconds * Stopwatch.Frequency, long.MaxValue / 2);
        _failures.Enqueue(now);
        while (_failures.Count > 0 && now - _failures.Peek() > window)
            _failures.Dequeue();
        if (_failures.Count >= limit.Failures)
            Stop($"it failed {limit.Failures} times within {Describe(limit.Within)}");
    }

    private sealed class Slot(InflectionSpec spec)
    {
        private volatile AInflection? _module;

        public InflectionSpec Spec { get; set; } = spec;

        public AInflection? Module
        {
            get => _module;
            set => _module = value;
        }

        public Type InputType { get; set; } = typeof(Message);

        /// <summary>The permissions the inflection's class requires (<see cref="RequiresPermissionAttribute"/>).</summary>
        public PermissionName[] Requires { get; set; } = [];

        // The kinds of proof its verb needs unless the line's @proof says otherwise ([DefaultProof]); none for any.
        public Proof[] DefaultProofs { get; set; } = [];

        /// <summary>Where it may let a message out, if its class doesn't say so itself (<see cref="Exit.Undeclared"/>).</summary>
        public Exit Exit { get; set; }

        public bool Broken { get; set; }

        // The instance whose StartAsync has been called, so each is started once.
        public AInflection? Started { get; set; }
    }

    private sealed record Route(Type Type, Slot[] Slots, Gate? Gate);

    /// <summary>A new spec to apply between messages.</summary>
    private sealed record Change(NodeSpec Spec, bool Reconfigure);

    /// <summary>Work to do between messages, and when it's done.</summary>
    private sealed class Job(Func<ValueTask> work)
    {
        public Func<ValueTask> Work { get; } = work;

        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>A message in the buffer, with the input it came in on.</summary>
    private readonly record struct Arrival(Message Message, int Input);
}
