using Meep2.SDK.Messages;

namespace Meep2.SDK.Modules;

/// <summary>
/// Whether a passthrough module, such as a <c>Send</c>, has done its work for one message: what <c>Confirm</c> below it
/// waits for (Q685).
/// </summary>
/// <remarks>
/// <para>
/// A passthrough module's messages go on downstream before it has handled them (Q157), so a module below can't tell
/// from the message alone whether it was sent. When a <c>Confirm</c> waits below a passthrough module, the runtime gives
/// each message a receipt as it passes, which the messages made from it inherit. The runtime settles it when the module
/// has handled the message: confirmed if it returned without emitting an error, failed if it threw or emitted one, or if
/// the message was dropped or expired before it was handled.
/// </para>
/// <para>
/// A module that learns only later whether its work succeeded, as a publisher learns from a broker's confirm, takes the
/// receipt with <see cref="ModuleContext.DeferReceipt"/> while handling the message, and settles it itself with
/// <see cref="Confirm"/> or <see cref="Fail"/>, from any thread.
/// </para>
/// </remarks>
public sealed class SendReceipt
{
    private readonly TaskCompletionSource<string?> _settled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _deferred;

    internal SendReceipt(ModuleInfo module, object owner)
    {
        Module = module;
        Owner = owner;
    }

    /// <summary>The module whose work it records.</summary>
    public ModuleInfo Module { get; }

    /// <summary>The runtime's place for the module, so a receipt is matched to the module it belongs to.</summary>
    internal object Owner { get; }

    /// <summary>Whether it's been confirmed or failed.</summary>
    public bool IsSettled => _settled.Task.IsCompleted;

    /// <summary>Whether it's been confirmed.</summary>
    public bool IsConfirmed => _settled.Task.IsCompletedSuccessfully && _settled.Task.Result is null;

    /// <summary>Why it failed, or null if it hasn't (yet).</summary>
    public string? Failure => _settled.Task.IsCompletedSuccessfully ? _settled.Task.Result : null;

    /// <summary>Completes once it's been settled.</summary>
    public Task Settled => _settled.Task;

    /// <summary>Whether the module took it to settle itself.</summary>
    internal bool IsDeferred => Volatile.Read(ref _deferred) != 0;

    /// <summary>Says the module's work for the message succeeded. Does nothing if it's settled already.</summary>
    /// <returns>True if this settled it.</returns>
    public bool Confirm() => _settled.TrySetResult(null);

    /// <summary>Says the module's work for the message failed. Does nothing if it's settled already.</summary>
    /// <param name="why">What went wrong, in words for the person reading the error Confirm makes of it.</param>
    /// <returns>True if this settled it.</returns>
    public bool Fail(string why)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(why);
        return _settled.TrySetResult(why);
    }

    /// <summary>"Send.RabbitMQ (confirmed)", "… (waiting)" or "… (failed: why)".</summary>
    public override string ToString() =>
        $"{Module} ({(IsConfirmed ? "confirmed" : Failure is { } why ? $"failed: {why}" : "waiting")})";

    /// <summary>Marks it as the module's to settle. True the first time.</summary>
    internal bool Defer() => Interlocked.Exchange(ref _deferred, 1) == 0;

    // A message's receipts: null, one SendReceipt, or a SendReceipt[] of two or more. Changed only by swapping the
    // whole value, so readers on other threads see one set or the other.

    /// <summary>Adds a receipt to a message's.</summary>
    internal static void Add(Message message, SendReceipt receipt)
    {
        while (true)
        {
            var current = Volatile.Read(ref message.ReceiptsValue);
            object next = current switch
            {
                null => receipt,
                SendReceipt one => new[] { one, receipt },
                SendReceipt[] many => (SendReceipt[])[.. many, receipt],
                _ => receipt,
            };
            if (Interlocked.CompareExchange(ref message.ReceiptsValue, next, current) == current)
                return;
        }
    }

    /// <summary>The receipts a message carries, its own and those it inherited.</summary>
    internal static IEnumerable<SendReceipt> Of(Message message)
    {
        switch (Volatile.Read(ref message.ReceiptsValue))
        {
            case SendReceipt one:
                yield return one;
                break;
            case SendReceipt[] many:
                foreach (var each in many)
                    yield return each;
                break;
        }
    }

    /// <summary>
    /// What a new message inherits from its parents: every receipt they carry, each once. Settled ones are kept, so a
    /// failure further up still reaches a Confirm below.
    /// </summary>
    internal static object? Inherit(Parents parents)
    {
        object? only = null;
        List<SendReceipt>? all = null;
        foreach (var parent in parents)
        {
            var value = Volatile.Read(ref parent.ReceiptsValue);
            if (value is null || ReferenceEquals(value, only))
                continue;
            if (only is null && all is null)
            {
                only = value;
                continue;
            }
            all ??= [.. Flatten(only)];
            foreach (var receipt in Flatten(value))
            {
                if (!all.Contains(receipt))
                    all.Add(receipt);
            }
        }
        return all is null ? only : all.Count == 1 ? all[0] : all.ToArray();
    }

    private static IEnumerable<SendReceipt> Flatten(object? value) => value switch
    {
        SendReceipt one => [one],
        SendReceipt[] many => many,
        _ => [],
    };
}
