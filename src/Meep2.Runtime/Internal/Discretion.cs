using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;

namespace Meep2.Runtime.Internal;

/// <summary>
/// What a pipeline says of its messages where that leaves it by itself: in its log, in the traces of its messages, in
/// its notices and in a dry run's output (sensitivity.md, Q845). An error's text may quote the message it's about, so
/// from delicate up it's left out, unless whoever runs the pipeline, or the pipeline itself with
/// <see cref="MeepPermissions.SensitivityReveal"/>, asked for that level to be shown (Q846).
/// </summary>
/// <remarks>The <see cref="ErrorMessage"/> keeps its text: a module that handles errors gets them whole.</remarks>
internal sealed class Discretion(Pipeline pipeline)
{
    private static readonly PermissionName s_reveal = new(MeepPermissions.SensitivityReveal);

    /// <summary>Whether what's said of a message this sensitive may be shown. A grave one's never is.</summary>
    public bool Shows(Sensitivity level) =>
        level <= Sensitivity.Unmarked
        || (level < Sensitivity.Grave && (level <= pipeline.Options.Reveal || (level <= pipeline.Options.PipelineReveal && WhyNotHeld(level) is null)));

    /// <summary>
    /// Why the pipeline may not show all that its <c>reveal</c> asks for, to be said once as it starts, or null if it may.
    /// </summary>
    public string? WhyNotAll()
    {
        var asked = pipeline.Options.PipelineReveal;
        return asked <= pipeline.Options.Reveal || WhyNotHeld(asked) is not { } why
            ? null
            : $"The text of errors about {SensitivityLevels.NameOf(asked)} messages stays hidden, whatever reveal says: {why}";
    }

    /// <summary>An error as one line of a log: which module it's from, and its text, or what can be said of it.</summary>
    public string Line(ErrorMessage error)
    {
        var answered = error.AnsweredBy is { } answerer ? $", answered by {answerer}" : "";
        var from = $"error from {error.EmittedBy?.ToString() ?? "the pipeline"}{answered}";
        if (Shows(error.Sensitivity))
            return $"{from}: {error.Error}";
        var about = $"{from}, on a {SensitivityLevels.NameOf(error.Sensitivity)} message ({About(error).Id})";
        return Safe(error) is { Length: > 0 } safe
            ? $"{about}: {safe} {(error.SafeText.Length > 0 ? "The rest" : "Its text")} is hidden, as it may quote the message."
            : $"{about}. Its text is hidden, as it may quote the message.";
    }

    /// <summary>An error's text, or what can be said of it: what its module says is safe, or its exception's type.</summary>
    public string TextOf(ErrorMessage error) =>
        Shows(error.Sensitivity) ? error.Error : Safe(error) is { Length: > 0 } safe ? safe : Hidden(error.Sensitivity);

    /// <summary>
    /// What a module says of itself (<see cref="ModuleContext.Notice"/>), or that it said something, if it may quote a
    /// message it has taken that's too sensitive.
    /// </summary>
    public string Notice(Node node, string text, bool quotesMessages) =>
        !quotesMessages || Shows(node.MayQuote) ? text : $"said something about itself. {Hidden(node.MayQuote)}";

    /// <summary>What a dry run says a module would have done, without what it worked out from a message that's too sensitive.</summary>
    public WouldHave Of(WouldHave would) =>
        Shows(would.Input.Sensitivity)
            ? would
            : would with { Target = null, Refused = would.Refused is null ? null : Hidden(would.Input.Sensitivity) };

    /// <summary>In place of text that's left out: "It's hidden, as it may quote a classified message."</summary>
    public static string Hidden(Sensitivity level) => $"It's hidden, as it may quote a {SensitivityLevels.NameOf(level)} message.";

    // The message an error is about: what it was made from, or itself if that's only the pipeline's own credential.
    private static Message About(ErrorMessage error) =>
        error.Parent is { } parent and not VerifiedMessage { Kind: VerificationKind.Pipeline } ? parent : error;

    // An exception's type says what kind of thing went wrong, and can't quote anything.
    private static string Safe(ErrorMessage error) =>
        error.SafeText.Length > 0 ? error.SafeText : error.Exception is { } exception ? $"{exception.GetType().Name}." : "";

    private string? WhyNotHeld(Sensitivity level) =>
        pipeline.Gates.WhyNot(pipeline.Credential, s_reveal, PermissionTarget.Level(level), default);
}
