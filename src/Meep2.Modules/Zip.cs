using System.Globalization;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.State;
using Meep2.Shared;

namespace Meep2.Modules;

/// <summary>
/// Pairs a message from its first input with one from its second, as a <see cref="Zipped"/> message: in the order
/// they come, or by a key both sides share. In Meeplang, with two <c>+</c> lines feeding it: <c>Zip</c>, or
/// <c>Zip by msg.OrderId</c> to pair an order with its payment.
/// </summary>
/// <remarks>
/// A message waiting for its partner stays in flight, with its leases open. It becomes an error saying nothing came
/// to pair with it (Q131):
/// <list type="bullet">
/// <item>when it has waited <c>within</c>, or its own deadline passes, whichever is sooner;</item>
/// <item>when more than <c>limit</c> messages are waiting and it has waited longest, the limit being the pipeline's
/// buffer size unless it's given;</item>
/// <item>when the pipeline has nothing else left to do.</item>
/// </list>
/// When the pipeline's state is saved, a waiting message that carries no lease, as from an Interval or a Fetch, is saved
/// with it, since nothing outside would send it again; after a restart it waits again, its <c>within</c> counted from
/// the restart. A message with a lease isn't: whoever gave the lease sends it again (Q414, Q505). A changed <c>by</c>
/// starts afresh. It's at least once: a crash after a pair goes out and before the next flush leaves its saved half
/// waiting again. When the pipeline is stopped rather than finishing, nothing waiting becomes an error: what has no
/// lease is kept for the restart, and what has one is let go for its source to send again (Q510).
/// </remarks>
[Verb("Zip")]
[KeepsState]
[StateMerges(false)]
[Emits(typeof(Zipped))]
[Sensitivity(Sensitivity.Benign)]
public sealed class Zip(ZipParameters parameters) : AInflection<Message>
{
    private const string InOrder = "";

    // Messages waiting for a partner, from inputs 1 and 2, by key. Each is also in the order they came, and if it
    // has a time to give up, in order of that time. Each of these skips a message that has gone.
    private readonly Dictionary<string, Queue<Waiting>>[] _waiting = [new(StringComparer.Ordinal), new(StringComparer.Ordinal)];
    private readonly Queue<Waiting> _arrived = new();
    private readonly DueQueue<Waiting> _due = new();
    private int _count;

    // The waiting messages without a lease, by number, when the pipeline's state is saved; changes written at each flush.
    private StateMap<long, ZipWaiting>? _saved;
    private readonly List<Waiting> _added = [];
    private readonly List<long> _removed = [];
    private long _number;

    /// <inheritdoc/>
    protected override ValueTask StartAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!context.State.IsSaved)
            return ValueTask.CompletedTask;
        _saved = context.State.Map<long, ZipWaiting>("waiting", new StateOptions { Shape = $"by={parameters.By}" });
        context.State.Writing = WriteWaiting;
        foreach (var (number, saved) in _saved.OrderBy(w => w.Key))
        {
            var message = saved.Message.Value;
            context.Keep(message);
            var waiting = Wait(message, saved.Input, saved.Key, context);
            waiting.Number = number;
            _due.Add(waiting, context);
            _number = number + 1;
        }
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    protected override ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken)
    {
        var input = context.Input;
        if (input is not (1 or 2))
        {
            context.EmitError($"Zip pairs messages from two inputs, its first and second, but this came in on input {input}.");
            return ValueTask.CompletedTask;
        }
        string key;
        try
        {
            key = parameters.By is { } by ? Convert.ToString(by.Evaluate(message), CultureInfo.InvariantCulture) ?? InOrder : InOrder;
        }
        catch (EvaluationException exception)
        {
            context.EmitError(exception.Message, exception);
            return ValueTask.CompletedTask;
        }

        if (Partner(2 - input, key, context) is { } partner)
        {
            var (left, right) = input == 1 ? (message, partner.Message) : (partner.Message, message);
            context.Emit(new Zipped(left, right) { Parents = [left, right] });
            Compact();
            return ValueTask.CompletedTask;
        }

        context.Keep(message);
        var waiting = Wait(message, input, key, context);
        _due.Add(waiting, context);
        if (_saved is not null && !message.Leases.Any())
        {
            waiting.Number = _number++;
            _added.Add(waiting);
            context.State.Pending();
        }
        var limit = parameters.Limit ?? context.BufferSize;
        while (_count > limit && Oldest() is { } oldest)
            GiveUp(oldest, context, $" before {limit} messages were waiting, Zip's limit");
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    protected override ValueTask FlushAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        if (context.Finishing)
        {
            // A pipeline being stopped, rather than one that has finished, keeps what's waiting for the restart when
            // its state is saved (Q510). What has a lease is let go, for whoever gave the lease to send again.
            if (context.Stopping.IsCancellationRequested && _saved is not null)
            {
                foreach (var leased in _arrived.Where(waiting => !waiting.Gone && waiting.Number < 0))
                    Gone(leased, context);
                return ValueTask.CompletedTask;
            }
            while (Oldest() is { } oldest)
                GiveUp(oldest, context, "");
            _due.Clear();
            return ValueTask.CompletedTask;
        }

        // A flush Zip asked for: messages whose time has come give up.
        while (_due.TakeDue(context) is { } next)
            GiveUp(next, context, next.Expires ? " before it expired" : $" within {DurationText.Write(parameters.Within!.Value)}");
        Compact();
        return ValueTask.CompletedTask;
    }

    private Waiting Wait(Message message, int input, string key, ModuleContext context)
    {
        var due = long.MaxValue;
        var expires = false;
        var now = DueQueue<Waiting>.Now(context);
        if (parameters.Within is { } within)
            due = DueQueue<Waiting>.After(context, now, within);
        if (message.Expires is { } deadline && DueQueue<Waiting>.After(context, now, deadline.Remaining) < due)
        {
            due = DueQueue<Waiting>.After(context, now, deadline.Remaining);
            expires = true;
        }
        var waiting = new Waiting(message, input, key, due, expires);
        var mine = _waiting[input - 1];
        if (!mine.TryGetValue(key, out var queue))
            mine[key] = queue = new Queue<Waiting>();
        queue.Enqueue(waiting);
        _arrived.Enqueue(waiting);
        _count++;
        return waiting;
    }

    // The message that has waited longest for a partner with this key on one side, which stops waiting.
    private Waiting? Partner(int side, string key, ModuleContext context)
    {
        var others = _waiting[side];
        if (!others.TryGetValue(key, out var queue))
            return null;
        Waiting? partner = null;
        while (partner is null && queue.TryDequeue(out var next))
        {
            if (!next.Gone)
                partner = next;
        }
        if (queue.Count == 0)
            others.Remove(key);
        if (partner is not null)
            Gone(partner, context);
        return partner;
    }

    private Waiting? Oldest()
    {
        while (_arrived.TryPeek(out var next))
        {
            if (!next.Gone)
                return next;
            _arrived.Dequeue();
        }
        return null;
    }

    // A message that stops waiting without a partner, as an error made from it.
    private void GiveUp(Waiting waiting, ModuleContext context, string why)
    {
        Gone(waiting, context);
        var mine = _waiting[waiting.Input - 1];
        if (mine.TryGetValue(waiting.Key, out var queue))
        {
            while (queue.TryPeek(out var first) && first.Gone)
                queue.Dequeue();
            if (queue.Count == 0)
                mine.Remove(waiting.Key);
        }
        var which = waiting.Key == InOrder ? "" : $" with the key {waiting.Key}";
        context.Emit(new ErrorMessage { Error = $"Nothing came on Zip's input {3 - waiting.Input} to pair with this message{which}{why}.", Parents = [waiting.Message] });
    }

    private void Gone(Waiting waiting, ModuleContext context)
    {
        waiting.Gone = true;
        _count--;
        if (waiting.Number >= 0)
        {
            _removed.Add(waiting.Number);
            context.State.Pending();
        }
    }

    // At a flush, on Zip's turn: saves the messages that started waiting since the last, and forgets those that stopped.
    private void WriteWaiting()
    {
        if (_saved is not { } saved)
            return;
        foreach (var number in _removed)
            saved.Remove(number);
        foreach (var waiting in _added)
        {
            if (!waiting.Gone)
                saved[waiting.Number] = new ZipWaiting(new StateMessage(waiting.Message), waiting.Input, waiting.Key);
        }
        _removed.Clear();
        _added.Clear();
    }

    // Messages that paired away from the front of the queues stay in them until they reach it; rebuilds the queues
    // when they're mostly gone, so they can't grow while few messages wait.
    private void Compact()
    {
        if (_arrived.Count > 2 * _count + 64)
        {
            var live = _arrived.Where(w => !w.Gone).ToList();
            _arrived.Clear();
            foreach (var waiting in live)
                _arrived.Enqueue(waiting);
        }
        _due.Compact(_count);
    }

    private sealed class Waiting(Message message, int input, string key, long due, bool expires) : Scheduled(due)
    {
        public Message Message { get; } = message;
        public int Input { get; } = input;
        public string Key { get; } = key;

        // Whether the message's own deadline comes before within.
        public bool Expires { get; } = expires;

        // Its number in saved state, or -1 if it isn't saved.
        public long Number { get; set; } = -1;
    }
}

/// <summary>What <see cref="Zip"/> saves of a message waiting for its partner.</summary>
internal sealed record ZipWaiting(StateMessage Message, int Input, string Key) : IStateEntry<ZipWaiting>
{
    public static ZipWaiting Read(StateReader reader) => new(
        reader.ReadStateMessage() ?? throw new FormatException("a message Zip saved is missing"),
        reader.ReadInt32(),
        reader.ReadString() ?? "");

    public void Write(StateWriter writer)
    {
        writer.WriteStateMessage(Message);
        writer.WriteInt32(Input);
        writer.WriteString(Key);
    }
}

/// <summary>Parameters for <see cref="Zip"/>.</summary>
public sealed record ZipParameters
{
    /// <summary>The key that pairs a message from one input with one from the other. Without it, they pair in the order they come.</summary>
    public Computed<object?>? By { get; init; }

    /// <summary>
    /// How many messages can wait for a partner at once. When more are waiting, the one that has waited longest
    /// becomes an error. Without it, the pipeline's buffer size.
    /// </summary>
    public int? Limit
    {
        get;
        init => field = value is null or > 0 ? value : throw new ArgumentOutOfRangeException(nameof(Limit), "limit needs room for at least 1 message.");
    }

    /// <summary>How long a message waits for its partner before it becomes an error. Without it, it waits until its own deadline, if it has one.</summary>
    public TimeSpan? Within
    {
        get;
        init => field = value is null || value > TimeSpan.Zero ? value : throw new ArgumentOutOfRangeException(nameof(Within), "within must be longer than zero.");
    }
}
