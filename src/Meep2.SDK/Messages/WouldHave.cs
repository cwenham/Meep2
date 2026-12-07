namespace Meep2.SDK.Messages;

/// <summary>
/// What a module stubbed by a dry run (<c>meep run --dry</c>, record-replay.md Q437) would have done with a message:
/// the module, what it would have acted on, such as the file a Save would have written or the address a Send would
/// have sent to, and the message; and whether it would have been refused (Q445). A dry run's output is these, so it
/// says what would have gone where, and what wouldn't have been allowed.
/// </summary>
/// <param name="Module">The module that would have acted, as it's labelled: its name, or its verb and number.</param>
/// <param name="Target">What it would have acted on, worked out for the message, or null if it can't say.</param>
/// <param name="Input">The message it would have acted on.</param>
public sealed record WouldHave(string Module, string? Target, Message Input) : Message
{
    /// <summary>
    /// Why it would have been refused: a permission the message doesn't hold, or the module's own refusal, as of a
    /// path outside its <c>root=</c>. Null if it would have gone ahead.
    /// </summary>
    public string? Refused { get; init; }

    /// <summary>The module and its target, as a dry run writes them.</summary>
    public override string ToString() => (Refused, Target) switch
    {
        ({ } why, { } target) => $"{Module} would have been refused, for {target}: {why}",
        ({ } why, null) => $"{Module} would have been refused: {why}",
        (null, { } target) => $"{Module} would have: {target}",
        _ => $"{Module} would have acted on {Input.GetType().Name} {Input.Id}",
    };
}
