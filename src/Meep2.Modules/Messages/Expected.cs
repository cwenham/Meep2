using Meep2.SDK.Messages;
using Meep2.SDK.Tables;

namespace Meep2.Modules;

/// <summary>
/// What <see cref="Expect"/> emits when a message it expected didn't come: a key went quiet, or a message wasn't
/// followed by another with its key in time. Its parent is the last message seen for the key (for a follow-up, the
/// one that started the clock), or for a key expected from the start and never seen, the pipeline's own credential
/// (expect.md, Q379).
/// </summary>
public sealed record Missing : Message
{
    /// <summary>The key that's missing, as text; empty when Expect has no <c>by</c>, and so one key for everything.</summary>
    [Indexed]
    public required string Key { get; init; }

    /// <summary>When Expect last saw a message for the key, in UTC; null for a key from <c>keys</c> it has never seen.</summary>
    public DateTime? LastSeen { get; init; }

    /// <summary>When a message for the key was due, in UTC.</summary>
    public required DateTime Due { get; init; }

    /// <summary>Which <c>Missing</c> this is for the key since it went quiet: 1 for the first, more with <c>again</c>.</summary>
    public required int Times { get; init; }
}

/// <summary>
/// What <see cref="Expect"/> emits when a message comes for a key it reported <see cref="Missing"/>: a heartbeat that's
/// back, or a follow-up after its time (expect.md, Q382). Its parent is the message that came.
/// </summary>
public sealed record Late : Message
{
    /// <summary>The key, as text.</summary>
    [Indexed]
    public required string Key { get; init; }

    /// <summary>When Expect last saw a message for the key before the gap, in UTC; null for a key from <c>keys</c> never seen before.</summary>
    public DateTime? LastSeen { get; init; }

    /// <summary>When the key went missing: when the first <see cref="Missing"/> for it was due, in UTC.</summary>
    public required DateTime MissingSince { get; init; }

    /// <summary>How many <see cref="Missing"/> messages went out for the key while it was missing.</summary>
    public required int Times { get; init; }
}
