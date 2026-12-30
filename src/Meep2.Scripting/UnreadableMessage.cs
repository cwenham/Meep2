using Meep2.SDK.Messages;
using Meep2.SDK.Modules;

namespace Meep2.Scripting;

/// <summary>
/// What a script or template sees in place of a message more sensitive than the one it runs for, such as the parent of
/// one that <c>@lower</c> lowered (sensitivity.md, Q843). It's there, so listing a message's members doesn't fail, but
/// reading anything of it does.
/// </summary>
/// <param name="From">The message the script runs for.</param>
/// <param name="Ancestor">The one it can't read.</param>
internal sealed record UnreadableMessage(Message From, Message Ancestor)
{
    /// <summary>Why it can't be read, to throw.</summary>
    public EvaluationException Refused() => AncestorReads.Refused(From, Ancestor, $"The {Ancestor.GetType().Name} read here");
}
