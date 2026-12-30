using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;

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
    /// <exception cref="PermissionDeniedException">It doesn't.</exception>
    public void Demand(string permission, Message message, ModuleContext context) =>
        context.DemandFile(permission, message, Path, writtenInFull: WrittenInFull);

    /// <summary>
    /// Refuses unless <paramref name="message"/> may be written to the file: it holds <c>meep.files.write</c> for it, and
    /// isn't too sensitive to be kept on the disk (sensitivity.md, Q848).
    /// </summary>
    /// <exception cref="PermissionDeniedException">It doesn't hold it.</exception>
    /// <exception cref="NotClearedException">It's too sensitive.</exception>
    public void DemandWrite(Message message, ModuleContext context)
    {
        Demand(MeepPermissions.FilesWrite, message, context);
        context.DemandClear(message, Exit.Disk(FilePlace.Of(Path), Path, WrittenInFull));
    }

    /// <summary>
    /// What a dry run says of a module that would have read or written the file a path names (Q445, Q446): the file,
    /// and whether it would have been refused, and why.
    /// </summary>
    /// <param name="resolve">Works out the file, as <see cref="For"/> does with the module's parameters.</param>
    /// <param name="demand">Checks it, as the module would: <see cref="Demand"/> or <see cref="DemandWrite"/>.</param>
    public static DryAction Dry(Func<MessagePath> resolve, Action<MessagePath> demand)
    {
        ArgumentNullException.ThrowIfNull(resolve);
        ArgumentNullException.ThrowIfNull(demand);
        MessagePath file;
        try
        {
            file = resolve();
        }
        catch (PathRefusedException exception)
        {
            return new DryAction(null) { Refused = exception.Message };
        }
        return DryAction.Demanding(file.Path, () => demand(file));
    }
}
