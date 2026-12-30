using Meep2.SDK.Messages;
using Meep2.SDK.Modules;

namespace Meep2.Modules;

/// <summary>
/// Raises how sensitive messages are, part-way down a pipeline (sensitivity.md, Q839). In Meeplang:
/// <c>Mark compromising</c>, or <c>Mark classified where msg.Text.Contains("PRIVATE KEY")</c>.
/// </summary>
/// <remarks>
/// <para>
/// What goes on is a copy at that level, whose parent is the message that came, since a message can't change once it's
/// made. One that's as sensitive already goes on as it is, and so does one the condition is false for or doesn't fit: Mark
/// isn't a filter. It never lowers a level, so text from outside can only ever make a message more protected.
/// </para>
/// <para>
/// An error goes on as it is too. It's as sensitive as the message it's about, and marking the module that makes it, with
/// <c>@sensitivity</c>, is what raises it.
/// </para>
/// </remarks>
[Verb("Mark", Usage = "takes a level, and a condition if only some messages need it, as in Mark compromising where msg.Text.Contains(\"password\")")]
[EmitsInput]
[Sensitivity(Sensitivity.Benign)]
public sealed class Mark(MarkParameters parameters) : AInflection<Message>
{
    /// <inheritdoc/>
    protected override ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(context);
        try
        {
            context.Emit(message is ErrorMessage || message.Sensitivity >= parameters.Level || !Matches(message)
                ? message
                : message with { Sensitivity = parameters.Level });
        }
        catch (EvaluationException exception)
        {
            // It might have needed marking, so it doesn't go on without.
            context.EmitError(exception.Message, exception);
        }
        return ValueTask.CompletedTask;
    }

    private bool Matches(Message message) =>
        parameters.Where is not { } where || (where.AppliesTo(message.GetType()) && where.Evaluate(message));
}

/// <summary>Parameters for <see cref="Mark"/>.</summary>
public sealed record MarkParameters : ICheckedParameters, IMarkingParameters
{
    /// <summary>The level messages are raised to: <c>delicate</c>, <c>compromising</c>, <c>classified</c> or <c>grave</c>.</summary>
    [Positional]
    public required Sensitivity Level { get; init; }

    /// <summary>
    /// Which messages to mark, worked out for each. Without it, all of them. It isn't a filter's condition: messages it
    /// doesn't fit go past.
    /// </summary>
    public Computed<bool>? Where { get; init; }

    /// <inheritdoc/>
    public bool MarksAll => Where is null;

    /// <inheritdoc/>
    public string? WhyNot() => Level switch
    {
        Sensitivity.Unmarked => "raises a message's level, and unmarked means nobody has said what that is, so Mark unmarked would do nothing",
        Sensitivity.Benign => "raises a message's level, and none is lower than benign, so Mark benign would do nothing",
        _ => null,
    };
}
