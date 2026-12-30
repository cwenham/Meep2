using Meep2.SDK.Messages;
using Meep2.SDK.Modules;

namespace Meep2.Modules;

/// <summary>
/// Gathers back what came from each message of a module further up into one <see cref="Batched"/>, sent once nothing
/// else made from that message is left in the pipeline. In Meeplang: <c>Batch by fam.Chat</c>, under, say, an
/// <c>Extract split=lines</c> that turned each of Chat's files into many messages (gather.md). A batch holds the
/// messages in the order they came.
/// </summary>
/// <remarks>
/// Only what reaches this module is gathered: messages a <c>Where</c> dropped, or errors that went elsewhere, aren't
/// in the batch, but they're waited for, so the batch goes out once they've gone. Nothing is gathered for a message
/// none of whose descendants reached here. With <c>within=</c>, what has come goes out that long after the first
/// piece if the rest haven't finished (Q668). The messages held stay in flight, with their leases open, until the
/// batch has finished, as with any batch. They aren't saved with the pipeline's state: after a restart, whatever made
/// them has to make them again (Q669).
/// </remarks>
[Verb("Batch", Inflection = "Origin")]
[KeepsState]
[Emits(typeof(Batched))]
[Sensitivity(Sensitivity.Benign)]
public sealed class BatchByOrigin(BatchByOriginParameters parameters) : AInflection<Message>
{
    // What's held for each origin, in the order the origins first reached here, and those whose descendants are done.
    // All of it is guarded by locking _held, as done is called on other threads.
    private readonly Dictionary<Message, Gathering> _held = new(ReferenceEqualityComparer.Instance);
    private readonly List<Message> _order = [];
    private readonly HashSet<Message> _done = new(ReferenceEqualityComparer.Instance);
    private ModuleContext? _context;

    // The pieces of one origin that have come, and when they go out if the rest haven't (within=, Q668).
    private sealed class Gathering(DateTimeOffset? due)
    {
        public List<Message> Items { get; } = [];
        public DateTimeOffset? Due { get; } = due;
    }

    /// <inheritdoc/>
    protected override ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken)
    {
        _context = context;
        if (parameters.By.Of(message) is not { } origin)
        {
            context.EmitError($"Batch by {parameters.By} was given a message that didn't come from {parameters.By.Module}, so it can't tell which batch it belongs to.");
            return ValueTask.CompletedTask;
        }
        lock (_held)
        {
            if (!_held.TryGetValue(origin, out var gathering))
            {
                _held[origin] = gathering = new Gathering(context.Time.GetUtcNow() + parameters.Within);
                _order.Add(origin);
                WakeUp(context);
            }
            gathering.Items.Add(message);
        }
        if (!context.KeepUntilDone(message, origin, () => Done(origin)))
        {
            lock (_held)
            {
                if (_held[origin].Items.Remove(message) && _held[origin].Items.Count == 0)
                {
                    _held.Remove(origin);
                    _order.Remove(origin);
                }
            }
            context.EmitError($"Batch by {parameters.By} can't tell when everything from {parameters.By.Module}'s message is done, so it can't gather it.");
        }
        return ValueTask.CompletedTask;
    }

    // Everything made from an origin has left the pipeline but what's held here: its batch can go, unless within= sent
    // it already and nothing has come since.
    private void Done(Message origin)
    {
        lock (_held)
        {
            if (_held.ContainsKey(origin) && _done.Add(origin) && _context is { } context)
                WakeUp(context);
        }
    }

    // Asks for a flush when the next batch is due: now if one is done, or when the soonest within= runs out. A request
    // replaces the last, so it's made under the lock, where nothing else can ask for a later one in between.
    private void WakeUp(ModuleContext context)
    {
        if (_done.Count > 0)
        {
            context.FlushAfter(TimeSpan.Zero);
            return;
        }
        var soonest = _held.Values.Select(g => g.Due).Min();
        if (soonest is { } due)
            context.FlushAfter(due - context.Time.GetUtcNow() is { Ticks: > 0 } wait ? wait : TimeSpan.Zero);
    }

    /// <inheritdoc/>
    protected override ValueTask FlushAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        // When the pipeline has nothing else left to do, what's held goes out as it is.
        List<List<Message>> ready = [];
        var early = 0;
        lock (_held)
        {
            var now = context.Time.GetUtcNow();
            foreach (var origin in _order.ToList())
            {
                var gathering = _held[origin];
                var done = _done.Remove(origin);
                if (!done && !context.Finishing && !(gathering.Due <= now))
                    continue;
                if (!done && !context.Finishing)
                    early++;
                if (gathering.Items.Count > 0)
                    ready.Add(gathering.Items);
                _held.Remove(origin);
                _order.Remove(origin);
            }
            WakeUp(context);
        }
        if (early > 0)
        {
            context.Notice($"Batch by {parameters.By} sent what had come from {early} of {parameters.By.Module}'s messages after {parameters.Within}, " +
                "before the rest were done. Anything else from them will make another batch.", quotesMessages: false);
        }
        foreach (var items in ready)
            context.Emit(new Batched { Parents = new Parents(items) });
        return ValueTask.CompletedTask;
    }
}

/// <summary>Parameters for <see cref="BatchByOrigin"/>.</summary>
public sealed record BatchByOriginParameters
{
    /// <summary>The module whose messages to gather back by, written <c>by fam.Chat</c>.</summary>
    public required OriginReference By { get; init; }

    /// <summary>
    /// How long after the first piece from a message comes its batch goes out, if the rest haven't finished by then.
    /// Anything that comes from it later makes another batch (Q668).
    /// </summary>
    public TimeSpan? Within
    {
        get;
        init => field = value is null || value > TimeSpan.Zero ? value : throw new ArgumentOutOfRangeException(nameof(Within), "within must be longer than zero.");
    }
}
