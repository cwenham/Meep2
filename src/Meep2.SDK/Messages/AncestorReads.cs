using Meep2.SDK.Library;
using Meep2.SDK.Modules;

namespace Meep2.SDK.Messages;

/// <summary>
/// What a pipeline may read of a message's ancestors from it (sensitivity.md, Q843). An ancestor is more sensitive than
/// the message only where a line's <c>@lower</c> said that what it made was less so. What's made from the ancestor
/// further down would take the message's level, which would be too low, so expressions, templates and scripts can't
/// read it, unless their line names the members they need with <c>@expose</c> (<see cref="Exposures"/>).
/// </summary>
/// <remarks>
/// It isn't asked of a verb's own code, which may read <see cref="Message.Fam"/> and <see cref="Message.Parents"/> as it
/// likes: a plugin is trusted code, and names a more sensitive message among its parents if it makes something of one.
/// </remarks>
public static class AncestorReads
{
    /// <summary>
    /// Whether <paramref name="ancestor"/> may be read from <paramref name="message"/>: it's no more sensitive, or it's an
    /// item looked up in the library, as <c>library["Countries"]["GB"]</c>, which is a message but no ancestor of this one.
    /// </summary>
    public static bool Allows(Message message, Message ancestor)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(ancestor);
        return ancestor.Sensitivity <= message.Sensitivity || ancestor is BookItem { IsStamped: false };
    }

    /// <summary>Why <paramref name="ancestor"/> can't be read from <paramref name="message"/>, for one that <see cref="Allows"/> says can't be.</summary>
    /// <param name="message">The message it's read from.</param>
    /// <param name="ancestor">The ancestor.</param>
    /// <param name="written">How the pipeline reaches it, as in <c>fam.Transcript</c>, or what it is.</param>
    public static EvaluationException Refused(Message message, Message ancestor, string written)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(ancestor);
        var instead = ancestor.Sensitivity == Sensitivity.Grave
            ? "Nothing exposes a grave message, so read it above the @lower."
            : $"Read it above the @lower, or name what's fit to use of it, as in @expose=\"fam.{ancestor.EmittedBy?.Name ?? ancestor.EmittedBy?.Verb ?? "Name"}.Member\".";
        return new EvaluationException(
            $"{written} is {SensitivityLevels.NameOf(ancestor.Sensitivity)} and this message is {SensitivityLevels.NameOf(message.Sensitivity)}, so what's made from it here would be marked too low. {instead}");
    }
}
