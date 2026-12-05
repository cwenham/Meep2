namespace Meep2.SDK.Messages;

/// <summary>
/// What a module stubbed by a dry run (<c>meep run --dry</c>, record-replay.md Q437) would have done with a message:
/// the module, what it would have acted on, such as the file a Save would have written or the address a Send would
/// have sent to, and the message. A dry run's output is these, so it says what would have gone where.
/// </summary>
/// <param name="Module">The module that would have acted, as it's labelled: its name, or its verb and number.</param>
/// <param name="Target">What it would have acted on, worked out for the message, or null if it can't say.</param>
/// <param name="Input">The message it would have acted on.</param>
public sealed record WouldHave(string Module, string? Target, Message Input) : Message
{
    /// <summary>The module and its target, as a dry run writes them.</summary>
    public override string ToString() => Target is null ? $"{Module} would have acted on {Input.GetType().Name} {Input.Id}" : $"{Module} would have: {Target}";
}
