using Meep2.SDK.Messages;
using Meep2.SDK.Security;

namespace Meep2.Runtime.Internal;

/// <summary>
/// Whether a pipeline's lines may say that what they make is less sensitive than what it's made from, with <c>@lower</c>
/// and <c>@expose</c> (sensitivity.md, Q842–Q844): if the pipeline holds <see cref="MeepPermissions.SensitivityLower"/>
/// for the level it's lowered from. It's the pipeline's own credential that's asked, not the message's, since the line
/// chooses the level and nothing in a message does.
/// </summary>
/// <remarks>
/// What can't be lowered keeps its level and goes on, so nothing is ever marked lower than it should be. The pipeline
/// says so the first time, since the line isn't doing what it says.
/// </remarks>
internal sealed class Lowering(Pipeline pipeline)
{
    private static readonly PermissionName s_lower = new(MeepPermissions.SensitivityLower);

    /// <summary>How sensitive a message a module is emitting is, which would be <paramref name="level"/> without its line's <c>@lower</c>.</summary>
    public Sensitivity Of(Node from, Message message, Sensitivity level)
    {
        var lower = from.Options.Lower;
        if (lower == Sensitivity.Unmarked || level <= lower || message is ErrorMessage)
            return level;
        if (WhyNot(message, level) is not { } why)
            return lower;
        if (from.FirstNotLowered(level))
        {
            var (was, asked) = (SensitivityLevels.NameOf(level), SensitivityLevels.NameOf(lower));
            pipeline.Notify($"{from.Info} makes messages that stay {was}, though its line says @lower={asked}: {why}");
        }
        return level;
    }

    /// <summary>Why the pipeline may not lower anything from <paramref name="level"/>, or null if it may.</summary>
    public string? WhyNotHeld(Sensitivity level) =>
        level == Sensitivity.Grave
            ? "nothing lowers a grave message."
            : pipeline.Gates.WhyNot(pipeline.Credential, s_lower, PermissionTarget.Level(level), default);

    private string? WhyNot(Message message, Sensitivity level) =>
        HeldMessages.In(message.GetType())
            ? $"a {message.GetType().Name} holds the messages it's made from, which are as sensitive as they were. Lower what's made from it instead."
            : WhyNotHeld(level);
}
