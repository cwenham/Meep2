using Meep2.SDK.Messages;

namespace Meep2.Modules;

/// <summary>
/// What a meep:// Send has to send to one inbox, and has sent without its being acknowledged: each message numbered in
/// its session, held until the receiver takes it, and sent again from the first not taken after a reconnect (Q456).
/// Holds at most <see cref="Capacity"/>; <see cref="AddAsync"/> waits for room (Q458). Safe to use from the module and
/// its connection at once.
/// </summary>
/// <param name="capacity">The most messages held, sent or not.</param>
/// <param name="released">Told of messages it stops holding, acknowledged or expired, so the module can let them go.</param>
internal sealed class MeepOutbox(int capacity, Action<Message>? released = null)
{
    private readonly Lock _lock = new();
    private readonly LinkedList<(long Sequence, Message Message)> _held = new();
    private LinkedListNode<(long Sequence, Message Message)>? _unsent;
    private long _next = 1;
    private long _acknowledged;
    private TaskCompletionSource _changed = New();

    /// <summary>The session its messages are numbered in, the same across reconnects.</summary>
    public Guid Session { get; } = Guid.NewGuid();

    /// <summary>The most messages held.</summary>
    public int Capacity => capacity;

    /// <summary>How many messages are held: waiting to be sent, or to be acknowledged.</summary>
    public int Count
    {
        get
        {
            lock (_lock)
                return _held.Count;
        }
    }

    /// <summary>The highest sequence number acknowledged.</summary>
    public long Acknowledged
    {
        get
        {
            lock (_lock)
                return _acknowledged;
        }
    }

    /// <summary>How many messages were dropped because they expired before they could be sent.</summary>
    public long Expired { get; private set; }

    /// <summary>Completes the next time something changes: a message added, acknowledged or put back to send.</summary>
    public Task Changed
    {
        get
        {
            lock (_lock)
                return _changed.Task;
        }
    }

    /// <summary>Adds a message, waiting while the outbox is full.</summary>
    public async ValueTask AddAsync(Message message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        while (true)
        {
            Task changed;
            lock (_lock)
            {
                if (_held.Count < capacity)
                {
                    var node = _held.AddLast((_next++, message));
                    _unsent ??= node;
                    Signal();
                    return;
                }
                changed = _changed.Task;
            }
            await changed.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The next messages to send, up to <paramref name="most"/>, and none numbered past <paramref name="through"/>, the
    /// most the receiver will take; or an empty list with nothing to send. Messages past their deadline are dropped
    /// instead, and counted. Each after the first is numbered one more, since those dropped are left out only at the end.
    /// </summary>
    public IReadOnlyList<Message> Take(int most, long through, out long first)
    {
        var taken = new List<Message>();
        List<Message>? expired = null;
        first = 0;
        lock (_lock)
        {
            while (_unsent is { } node && taken.Count < most && node.Value.Sequence <= through)
            {
                _unsent = node.Next;
                if (taken.Count == 0 && node.Value.Message.Expires is { HasPassed: true })
                {
                    _held.Remove(node); // never sent, so no gap to explain
                    (expired ??= []).Add(node.Value.Message);
                    Expired++;
                    continue;
                }
                if (taken.Count == 0)
                    first = node.Value.Sequence;
                else if (node.Value.Sequence != first + taken.Count)
                {
                    _unsent = node; // numbers must run on without a gap within a frame
                    break;
                }
                taken.Add(node.Value.Message);
            }
            if (taken.Count == 0)
                first = 0;
            else if (_held.Count < capacity)
                Signal();
        }
        Release(expired);
        return taken;
    }

    /// <summary>Lets go of every message up to <paramref name="through"/>, which the receiver has taken.</summary>
    public void Acknowledge(long through)
    {
        List<Message>? taken = null;
        lock (_lock)
        {
            if (through <= _acknowledged)
                return;
            _acknowledged = through;
            while (_held.First is { } first && first.Value.Sequence <= through)
            {
                if (ReferenceEquals(_unsent, first))
                    _unsent = first.Next;
                (taken ??= []).Add(first.Value.Message);
                _held.RemoveFirst();
            }
            Signal();
        }
        Release(taken);
    }

    /// <summary>Puts every message not yet acknowledged back to be sent, after a reconnect.</summary>
    public void Rewind()
    {
        lock (_lock)
        {
            _unsent = _held.First;
            Signal();
        }
    }

    /// <summary>How many messages wait to be sent numbered no higher than <paramref name="through"/>, counting up to 64.</summary>
    public int ReadyToSend(long through)
    {
        lock (_lock)
        {
            var ready = 0;
            for (var node = _unsent; node is not null && node.Value.Sequence <= through && ready < MeepSender.MostInFrame; node = node.Next)
                ready++;
            return ready;
        }
    }

    /// <summary>Whether a message has been sent and not yet acknowledged.</summary>
    public bool InFlight
    {
        get
        {
            lock (_lock)
                return _held.First is { } first && !ReferenceEquals(first, _unsent);
        }
    }

    // Outside the lock, so whatever the module does with them can't hold up the connection.
    private void Release(List<Message>? messages)
    {
        if (released is null || messages is null)
            return;
        foreach (var message in messages)
            released(message);
    }

    private void Signal()
    {
        var changed = _changed;
        _changed = New();
        changed.TrySetResult();
    }

    private static TaskCompletionSource New() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
