using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.State;

namespace Meep2.Modules;

/// <summary>
/// Gathers messages into a <see cref="Batched"/> message: so many at a time, or whatever has come within a while of the
/// first, whichever is first. In Meeplang: <c>Batch 100</c>, <c>Batch within=1s</c>, or <c>Batch 100 within=1s</c>.
/// </summary>
/// <remarks>
/// <para>
/// The messages in a batch stay in flight, with their leases open, until the batch and everything made from it has
/// finished, so a batch of queue messages is acknowledged only once it's done with (round 3, section 5). When the
/// pipeline has nothing else left to do, a part-filled batch goes out as it is.
/// </para>
/// <para>
/// When the pipeline is stopped, as by the daemon restarting, and its state is saved, a part-filled batch isn't sent:
/// the messages in it without a lease are kept for the restart, and those with one are let go for their source to send
/// again (Q510).
/// </para>
/// <para>
/// When the pipeline's state is saved, the messages it holds that carry no lease, as from an Interval or a Fetch, are
/// saved with it, since nothing outside would send them again; after a restart they start the batch, which goes out
/// <c>within</c> after it. Messages with a lease aren't: whoever gave the lease sends them again (Q414, Q505). It's at
/// least once: a crash after a batch goes out and before the next flush sends its saved messages again.
/// </para>
/// </remarks>
[Verb("Batch", Usage = "takes a size, as in Batch 100, a time, as in Batch within=1s, or the module to gather back by, as in Batch by fam.Chat")]
[KeepsState]
[StateMerges(false)]
[Emits(typeof(Batched))]
[Sensitivity(Sensitivity.Benign)]
public sealed class Batch(BatchParameters parameters) : AInflection<Message>, IChosenByParameters<BatchParameters>
{
    private readonly List<Held> _items = [];

    // The messages held without a lease, by number, when the pipeline's state is saved; written at each flush.
    private StateMap<long, StateMessage>? _saved;
    private long _number;
    private bool _changed;

    /// <summary>Needs a size, a time, or both.</summary>
    public static string? WhyNot(BatchParameters parameters, Message message)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        return parameters.Size is null && parameters.Within is null ? "needs a size, as in Batch 100, or a time, as in Batch within=1s" : null;
    }

    /// <inheritdoc/>
    protected override ValueTask StartAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!context.State.IsSaved)
            return ValueTask.CompletedTask;
        _saved = context.State.Map<long, StateMessage>("held");
        context.State.Writing = WriteHeld;
        foreach (var (number, saved) in _saved.OrderBy(h => h.Key))
        {
            // Kept, as a message just come would be, so a pipeline that finishes still sends them.
            context.Keep(saved.Value);
            _items.Add(new Held(saved.Value, number));
            _number = number + 1;
        }
        if (_items.Count >= parameters.Size)
            context.FlushAfter(TimeSpan.Zero);
        else if (_items.Count > 0 && parameters.Within is { } within)
            context.FlushAfter(within);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    protected override ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken)
    {
        context.Keep(message);
        _items.Add(new Held(message, _saved is not null && !message.Leases.Any() ? _number++ : -1));
        Changed(context);
        if (_items.Count == 1 && parameters.Within is { } within)
            context.FlushAfter(within);
        if (_items.Count >= parameters.Size)
            Send(context);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    protected override ValueTask FlushAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        // A pipeline being stopped, rather than one that has finished, keeps a part-filled batch for the restart when
        // its state is saved (Q510). What has a lease is let go, for whoever gave the lease to send again.
        if (context.Finishing && context.Stopping.IsCancellationRequested && _saved is not null)
        {
            _items.RemoveAll(held => held.Number < 0);
            return ValueTask.CompletedTask;
        }
        if (_items.Count > 0)
            Send(context);
        return ValueTask.CompletedTask;
    }

    private void Send(ModuleContext context)
    {
        context.Emit(new Batched { Parents = new Parents([.. _items.Select(h => h.Message)]) });
        _items.Clear();
        Changed(context);
    }

    private void Changed(ModuleContext context)
    {
        if (_saved is null)
            return;
        _changed = true;
        context.State.Pending();
    }

    // At a flush, on Batch's turn: makes the saved messages those held now.
    private void WriteHeld()
    {
        if (_saved is not { } saved || !_changed)
            return;
        _changed = false;
        var held = _items.Where(h => h.Number >= 0).ToDictionary(h => h.Number);
        foreach (var number in saved.Keys.Where(n => !held.ContainsKey(n)).ToList())
            saved.Remove(number);
        foreach (var (number, item) in held)
        {
            if (!saved.ContainsKey(number))
                saved[number] = new StateMessage(item.Message);
        }
    }

    // A message in the batch, and its number in saved state, or -1 if it isn't saved.
    private readonly record struct Held(Message Message, long Number);
}

/// <summary>Parameters for <see cref="Batch"/>.</summary>
public sealed record BatchParameters
{
    /// <summary>How many messages make a batch.</summary>
    [Positional]
    public int? Size
    {
        get;
        init => field = value is null or > 0 ? value : throw new ArgumentOutOfRangeException(nameof(Size), "A batch needs room for at least 1 message.");
    }

    /// <summary>How long after its first message a batch goes out, however few it has.</summary>
    public TimeSpan? Within
    {
        get;
        init => field = value is null || value > TimeSpan.Zero ? value : throw new ArgumentOutOfRangeException(nameof(Within), "within must be longer than zero.");
    }
}
