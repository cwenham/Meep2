using Meep2.SDK.Messages;
using Meep2.SDK.Tables;

namespace Meep2.Modules;

/// <summary>
/// What <see cref="Changed"/> emits with <c>per</c> for a key it remembers that didn't come in a round, such as a root
/// certificate that's been removed (changed.md, Q747). Its parent is the message the round came from, so <c>fam</c>
/// reaches the <c>Tick</c> that found it gone.
/// </summary>
public sealed record Gone : Message
{
    /// <summary>The key that's gone, as text.</summary>
    [Indexed]
    public required string Key { get; init; }

    /// <summary>When <see cref="Changed"/> last saw a message for the key, in UTC.</summary>
    public required DateTime LastSeen { get; init; }
}
