using System.Text.Json;
using Meep2.SDK.Messages;

namespace Meep2.Client;

/// <summary>What to show of the messages passing a module (<see cref="DaemonClient.TapAsync"/>). Every one of them, unless it says otherwise.</summary>
public sealed record TapRequest
{
    /// <summary>The condition a message has to meet to be shown, as Meeplang writes one: <c>msg.Count > 3</c>.</summary>
    public string? Where { get; init; }

    /// <summary>The share of messages to show, from just above 0 to 1, picked at random.</summary>
    public double Sample { get; init; } = 1;

    /// <summary>
    /// How sensitive a message may be and still have its content shown (sensitivity.md, Q847), up to classified. The
    /// credential must hold <c>meep.sensitivity.reveal</c> for it. Unmarked, as it is unless asked for, shows those that
    /// nobody has marked, and leaves the content out of the rest.
    /// </summary>
    public Sensitivity Reveal { get; init; }
}

/// <summary>Something a tap says: a message that passed (<see cref="TappedMessage"/>), or a word about the tap itself (<see cref="TapNotice"/>).</summary>
public abstract record TapEvent;

/// <summary>A message that passed the module.</summary>
/// <param name="Message">
/// The message, as the daemon writes it in JSON. One too sensitive to be shown says so with <c>hidden</c>, and has no
/// <c>content</c>.
/// </param>
/// <param name="Dropped">How many the tap has dropped so far, because the reader fell behind.</param>
/// <param name="Withheld">How many it has held back so far, as too sensitive to test against the condition.</param>
public sealed record TappedMessage(JsonElement Message, long Dropped, long Withheld) : TapEvent
{
    /// <summary>Whether the message's content was left out, as it's more sensitive than was asked to be revealed.</summary>
    public bool IsHidden => Message.TryGetProperty("hidden", out var hidden) && hidden.ValueKind == JsonValueKind.True;

    /// <summary>How sensitive the message is, by name, or <c>unmarked</c>.</summary>
    public string Sensitivity => Message.TryGetProperty("sensitivity", out var level) && level.GetString() is { } name ? name : "unmarked";
}

/// <summary>A word about the tap itself: that it has begun to hold messages back, and why.</summary>
/// <param name="Text">What it says.</param>
public sealed record TapNotice(string Text) : TapEvent;
