using Meep2.SDK.Messages;

namespace Meep2.SDK.State;

/// <summary>
/// A message kept in state that's made again only when it's first needed (state-store.md, "Messages in state"). A
/// restored map of many keys, each with a message, opens without making any of them; one never looked at is written
/// back as it was read, still unmade.
/// </summary>
public sealed class StateMessage
{
    private Message? _message;
    private readonly Func<byte[], Message>? _make;

    /// <summary>Holds a message that's already made.</summary>
    public StateMessage(Message message)
    {
        ArgumentNullException.ThrowIfNull(message);
        _message = message;
    }

    /// <summary>Holds a message as it was saved, to be made by <paramref name="make"/> when it's first needed.</summary>
    internal StateMessage(byte[] saved, Func<byte[], Message> make)
    {
        Saved = saved;
        _make = make;
    }

    /// <summary>The message, made now if it hasn't been.</summary>
    public Message Value
    {
        get
        {
            if (Volatile.Read(ref _message) is { } made)
                return made;
            var message = _make!(Saved!);
            return Interlocked.CompareExchange(ref _message, message, null) ?? message;
        }
    }

    /// <summary>Whether the message has been made, or was held made from the start.</summary>
    public bool IsMade => Volatile.Read(ref _message) is not null;

    /// <summary>The message as it was saved, which the store writes back as it is; null for one held made.</summary>
    internal byte[]? Saved { get; }

    /// <summary>Holds a message that's already made.</summary>
    public static implicit operator StateMessage?(Message? message) => message is null ? null : new StateMessage(message);

    /// <summary>Holds a message that's already made.</summary>
    public static StateMessage? From(Message? message) => message;
}
