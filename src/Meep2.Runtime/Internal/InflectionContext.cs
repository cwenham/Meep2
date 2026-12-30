using Meep2.SDK.Messages;
using Meep2.SDK.Modules;

namespace Meep2.Runtime.Internal;

/// <summary>
/// The context for a module that handles messages. One instance is reused for every message, which works because
/// the module handles one message at a time.
/// </summary>
internal sealed class InflectionContext(InflectionNode node) : NodeContext<InflectionNode>(node)
{
    private Message? _current;
    private ModuleInfo? _emitter;
    private bool _passedOn;
    private int _input;
    private bool _flushing;
    private bool _finishing;
    private string? _errorWhileHandling;

    // The most sensitive thing taken for the message being handled that wasn't in it, such as a marked file.
    private Sensitivity _taken;

    // For a module that waits for receipts (Confirm, Q685): whether each passthrough module that gave one is above it.
    private readonly Dictionary<object, bool> _above = new(ReferenceEqualityComparer.Instance);

    // Messages the module keeps after handling them (Keep), until it emits one made from them or lets them go.
    private readonly HashSet<Message> _kept = new(ReferenceEqualityComparer.Instance);

    // Whether any came since the module was last flushed as the pipeline finishes, so it needs that flush, again if it
    // has had one; and what it let out in those flushes, so that coming back round a loop doesn't count as new.
    private bool _needsLastFlush = true;
    private bool _lastFlushTaken; // from when that flush is claimed until it's done
    private readonly HashSet<Message> _letOutLast = new(ReferenceEqualityComparer.Instance);

    // Of those, the ones kept until what was made from their origin is done (KeepUntilDone), with the origin's scope,
    // which doesn't count them while they're kept; and the scopes this module waits on (gather.md).
    private readonly Dictionary<Message, OriginScope> _gathered = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<OriginScope> _waitingOn = [];

    // Leases this module made while handling the message, which it holds until it has finished with it (Q123), so
    // a lease that goes out on several messages can't close between them.
    private List<Lease>? _made;

    // While handling a message, the inflection doing the work, so the messages it emits record it.
    public override ModuleInfo Module => _emitter ?? Node.Info;

    public override Outlet Outlet => new NodeOutlet(Node, Module);

    public override string? TraceParent => Tracing.IsOn ? Tracing.TraceParent(Node, _current) : null;

    /// <summary>Whether the module emitted the message it was given, passing it on unchanged.</summary>
    public bool PassedOn => _passedOn;

    public override int Input => _input;

    public override bool Finishing => _flushing && _finishing;

    public override int BufferSize => Node.Capacity;

    public override ValueTask WaitForRoomAsync(CancellationToken cancellationToken) => Node.WaitForRoomAsync(cancellationToken);

    /// <summary>Whether the module keeps messages that came since it was last flushed as the pipeline finishes.</summary>
    public bool NeedsLastFlush
    {
        get
        {
            lock (_kept)
                return _needsLastFlush && _kept.Count > 0;
        }
    }

    /// <summary>Claims the flush <see cref="NeedsLastFlush"/> asks for. False if it no longer does.</summary>
    public bool TakeLastFlush()
    {
        lock (_kept)
        {
            if (!_needsLastFlush || _kept.Count == 0)
                return false;
            _needsLastFlush = false;
            _lastFlushTaken = true;
            return true;
        }
    }

    /// <summary>Whether the module keeps a message that carries a lease.</summary>
    public bool KeepsLeased
    {
        get
        {
            lock (_kept)
                return _kept.Any(message => message.Leases.Any());
        }
    }

    public void Begin(Message message, ModuleInfo emitter, int input)
    {
        _current = message;
        _emitter = emitter;
        _passedOn = false;
        _input = input;
        _errorWhileHandling = null;
        _taken = Sensitivity.Unmarked;
    }

    public override void Taken(Sensitivity level)
    {
        if (level <= Sensitivity.Unmarked)
            return;
        _taken = SensitivityLevels.Highest(_taken, level);
        Node.Takes(level);
    }

    // A new message, at least as sensitive as what was taken for it: once the message being handled is done with, nothing
    // says what a module makes it from, so it may be anything taken since the module started.
    private void Raise(Message message)
    {
        Raise(message, _current is null ? Node.TakenElsewhere : _taken);
        if (!message.IsStamped)
            Node.Makes(message.Sensitivity);
    }

    /// <summary>The first error the module emitted while handling the message, for its receipt (Q685), or null.</summary>
    public string? ErrorWhileHandling => _errorWhileHandling;

    public override SendReceipt? DeferReceipt()
    {
        if (_current is not { } message || !Node.IsPassthrough || !Node.Options.Receipted)
            return null;
        foreach (var receipt in SendReceipt.Of(message))
        {
            if (ReferenceEquals(receipt.Owner, Node) && !receipt.IsSettled)
            {
                receipt.Defer();
                return receipt;
            }
        }
        return null;
    }

    public override IReadOnlyList<SendReceipt> ReceiptsFor(Message message)
    {
        ArgumentNullException.ThrowIfNull(message);
        List<SendReceipt>? found = null;
        foreach (var receipt in SendReceipt.Of(message))
        {
            if (!_above.TryGetValue(receipt.Owner, out var above))
                _above[receipt.Owner] = above = receipt.Owner is InflectionNode sender && sender.Reaches(Node);
            if (above)
                (found ??= []).Add(receipt);
        }
        return found ?? (IReadOnlyList<SendReceipt>)[];
    }

    /// <summary>An inflection is starting, so what it opens and emits is its own.</summary>
    public void Starting(ModuleInfo inflection) => _emitter = inflection;

    /// <summary>The module is flushing what it keeps: it can emit with no message being handled.</summary>
    /// <param name="finishing">Whether nothing else is left for the pipeline to do.</param>
    public void BeginFlush(bool finishing)
    {
        _flushing = true;
        _finishing = finishing;
        _input = 0;
    }

    public void EndFlush()
    {
        if (_finishing)
        {
            lock (_kept)
                _lastFlushTaken = false;
        }
        _flushing = false;
        _finishing = false;
        ReleaseMadeLeases();
    }

    public override void Keep(Message message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (!message.IsStamped)
            throw new ArgumentException("Only a message the module has received can be kept.", nameof(message));
        // What it keeps as it's flushed, it had already.
        var isNew = !_flushing && !WasLetOutLast(message);
        lock (_kept)
        {
            if (!_kept.Add(message))
                return;
            _needsLastFlush |= isNew;
        }
        Node.Pipeline.Keep(message);
    }

    // Whether the module let this message out, or one it was made from, as it was flushed for the pipeline to finish.
    private bool WasLetOutLast(Message message)
    {
        if (_letOutLast.Count == 0)
            return false;
        var seen = new HashSet<Message>(ReferenceEqualityComparer.Instance);
        var next = new Stack<Message>([message]);
        while (next.TryPop(out var each))
        {
            if (!seen.Add(each))
                continue;
            if (_letOutLast.Contains(each))
                return true;
            foreach (var parent in each.Parents)
                next.Push(parent);
        }
        return false;
    }

    public override bool KeepUntilDone(Message message, Message origin, Action done)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(origin);
        ArgumentNullException.ThrowIfNull(done);
        if (OriginScope.In(message, origin) is not { } scope)
            return false;
        Keep(message);
        lock (_kept)
        {
            if (!_gathered.TryAdd(message, scope))
                return true;
        }
        // Kept, it no longer counts as being worked on from its origin. The message being handled is still counted
        // until its handling ends, so the origin can't finish before the module has had it.
        scope.Release();
        WaitFor(scope, _ => done());
        return true;
    }

    public override bool WhenDone(Message message, Message origin, Action<MessageOutcome> done)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(origin);
        ArgumentNullException.ThrowIfNull(done);
        if (OriginScope.In(message, origin) is not { } scope)
            return false;
        WaitFor(scope, done);
        return true;
    }

    // Waits for everything made from an origin to finish, unless this module is waiting for that already.
    private void WaitFor(OriginScope scope, Action<MessageOutcome> done)
    {
        lock (_kept)
        {
            if (!_waitingOn.Add(scope))
                return;
        }
        scope.WhenFinished(outcome =>
        {
            lock (_kept)
                _waitingOn.Remove(scope);
            done(outcome);
        });
    }

    public override IDisposable HoldOpen() => new PipelineHold(Node.Pipeline);

    public override void LetGo(Message message)
    {
        ArgumentNullException.ThrowIfNull(message);
        bool removed;
        lock (_kept)
            removed = _kept.Count > 0 && _kept.Remove(message);
        if (removed)
            LetGoOfKept(message, MessageOutcome.Completed);
    }

    // Lets the pipeline stop keeping a message, counting it back into its origin's scope first if it was gathered, as
    // letting go releases every scope it carries.
    private void LetGoOfKept(Message message, MessageOutcome outcome)
    {
        OriginScope? scope;
        lock (_kept)
            _gathered.Remove(message, out scope);
        scope?.AddRef();
        Node.Pipeline.LetGo(message, outcome);
    }

    public override void FlushAfter(TimeSpan delay) => Node.FlushAfter(delay);

    /// <summary>Lets go of everything kept, as the pipeline halts with nothing left to make of it.</summary>
    public void AbandonKept()
    {
        Message[] kept;
        lock (_kept)
        {
            kept = [.. _kept];
            _kept.Clear();
        }
        foreach (var message in kept)
            LetGoOfKept(message, MessageOutcome.Abandoned);
    }

    /// <summary>
    /// Lets go of the messages with leases that it still keeps after its last flush, for whoever gave the leases to send
    /// again. Does nothing if that flush is still to come, as when a message came after it, or is being done.
    /// </summary>
    public void AbandonLeased()
    {
        List<Message> leased;
        lock (_kept)
        {
            if (_lastFlushTaken || (_needsLastFlush && _kept.Count > 0))
                return;
            leased = [.. _kept.Where(message => message.Leases.Any())];
            _kept.ExceptWith(leased);
        }
        foreach (var message in leased)
            LetGoOfKept(message, MessageOutcome.Abandoned);
    }

    // A message made from kept messages carries them on, so the module stops keeping them once it's emitted.
    private void LetGoOfParents(Message message)
    {
        if (Finishing)
            _letOutLast.Add(message);
        if (message.Parents.Count == 0)
            return;
        List<Message>? released = null;
        lock (_kept)
        {
            if (_kept.Count == 0)
                return;
            foreach (var parent in message.Parents)
            {
                if (_kept.Remove(parent))
                    (released ??= []).Add(parent);
            }
        }
        foreach (var parent in released ?? [])
            LetGoOfKept(parent, MessageOutcome.Completed);
    }

    public void End()
    {
        _current = null;
        _emitter = null;
        ReleaseMadeLeases();
    }

    private void ReleaseMadeLeases()
    {
        if (_made is { Count: > 0 } made)
        {
            foreach (var lease in made)
                lease.Scope.Release();
            made.Clear();
        }
    }

    public override void Emit(Message message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var current = Current();
        if (current is not null && ReferenceEquals(message, current))
        {
            // Passing the message on unchanged. A passthrough module's messages have already gone on.
            _passedOn = true;
            if (!Node.IsPassthrough)
            {
                Node.Counters.Passed();
                Node.Taps.Offer(message);
                Node.Pipeline.Deliver(Node, message);
            }
            return;
        }
        if (message is ErrorMessage error && _current is not null)
            _errorWhileHandling ??= error.Error;
        Raise(message);
        Node.Pipeline.Emit(Node, Module, message, defaultParent: current);
        LetGoOfParents(message);
        LetGo(message); // a message it kept, passed on as it is
    }

    public override void EmitLater(Message message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.IsStamped)
            throw new ArgumentException("Only a new message can be emitted later, not one that has been emitted before.", nameof(message));
        Raise(message);
        Node.Pipeline.EmitLater(Node, Module, message, defaultParent: Current());
        LetGoOfParents(message);
    }

    public override Task<MessageOutcome> EmitLaterTracked(Message message)
    {
        ArgumentNullException.ThrowIfNull(message);
        Raise(message);
        var outcome = Node.Pipeline.EmitTracked(Node, Module, message, defaultParent: Current(), Inheritance.LineageOnly);
        LetGoOfParents(message);
        return outcome;
    }

    public override void Emit(Message message, Lease lease)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(lease);
        var current = Current();
        Raise(message);
        Node.Pipeline.EmitLeased(Node, Module, message, lease, defaultParent: current, holdUntilDone: _made ??= []);
        LetGoOfParents(message);
    }

    public override Task<MessageOutcome> EmitTracked(Message message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var current = Current();
        Raise(message);
        var outcome = Node.Pipeline.EmitTracked(Node, Module, message, defaultParent: current);
        LetGoOfParents(message);
        return outcome;
    }

    // The message being handled; null while flushing, when there isn't one.
    private Message? Current() => _current ?? (_flushing ? null : throw NotHandling());

    /// <summary>Emits an error in place of the message the module failed on.</summary>
    public void EmitFailure(Message message, Exception exception)
    {
        var error = new ErrorMessage { Error = exception.Message, Exception = exception, Parents = new Parents(message) };
        Raise(error, _taken);
        Node.Pipeline.Emit(Node, Module, error, defaultParent: message);
    }

    private InvalidOperationException NotHandling() =>
        new($"{Node.Info} tried to emit while it wasn't handling a message. Modules can only emit from HandleAsync and FlushAsync.");
}
