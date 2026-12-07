using Meep2.SDK.Messages;
using Meep2.SDK.Modules;

namespace Meep2.Modules;

/// <summary>
/// The file a module's path parameter names for a message, as Save, Record and Fetch.File work it out
/// (<see cref="Paths.Resolve"/>), with what checking it needs.
/// </summary>
/// <param name="Path">The file's full path.</param>
/// <param name="Pieces">The path's text, piece by piece, saying which pieces the message gave.</param>
internal sealed record MessagePath(string Path, IReadOnlyList<TextPiece> Pieces)
{
    /// <summary>Whether the pipeline wrote the path in full, so no message chose it (Q372).</summary>
    public bool WrittenInFull { get; } = Pieces.WrittenInFull();

    /// <summary>The file <paramref name="path"/> names for <paramref name="message"/>.</summary>
    /// <exception cref="EvaluationException">A hole couldn't be worked out for the message.</exception>
    /// <exception cref="PathRefusedException">The path breaks a rule <see cref="Paths.Resolve"/> keeps.</exception>
    public static MessagePath For(Computed<string> path, Message message, string? root, bool anyPath)
    {
        var pieces = path.Pieces(message);
        return new MessagePath(Paths.Resolve(pieces, root, anyPath), pieces);
    }

    /// <summary>Refuses unless <paramref name="message"/> holds <paramref name="permission"/> for the file.</summary>
    /// <exception cref="SDK.Security.PermissionDeniedException">It doesn't.</exception>
    public void Demand(string permission, Message message, ModuleContext context) =>
        context.DemandFile(permission, message, Path, writtenInFull: WrittenInFull);

    /// <summary>
    /// What a dry run says of a module that would have read or written the file a path names (Q445, Q446): the file,
    /// and whether it would have been refused, and why.
    /// </summary>
    /// <param name="permission">What the message must hold for the file.</param>
    /// <param name="resolve">Works out the file, as <see cref="For"/> does with the module's parameters.</param>
    /// <param name="message">The message.</param>
    /// <param name="context">The module's context.</param>
    public static DryAction Dry(string permission, Func<MessagePath> resolve, Message message, ModuleContext context)
    {
        MessagePath file;
        try
        {
            file = resolve();
        }
        catch (PathRefusedException exception)
        {
            return new DryAction(null) { Refused = exception.Message };
        }
        return DryAction.Demanding(file.Path, () => file.Demand(permission, message, context));
    }
}
