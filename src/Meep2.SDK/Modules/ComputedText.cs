using Meep2.SDK.Messages;

namespace Meep2.SDK.Modules;

/// <summary>Helpers for computed text.</summary>
public static class ComputedText
{
    /// <summary>
    /// Works out a text for one message, in pieces. A value that doesn't say how it was made is one piece, from the
    /// message unless it's the same for every message.
    /// </summary>
    /// <exception cref="EvaluationException">The value couldn't be worked out for this message.</exception>
    public static IReadOnlyList<TextPiece> Pieces(this Computed<string> computed, Message message)
    {
        ArgumentNullException.ThrowIfNull(computed);
        return computed is IComputedPieces pieces
            ? pieces.Pieces(message)
            : [new TextPiece(computed.Evaluate(message), FromMessage: !computed.IsConstant)];
    }

    /// <summary>The pieces' text, joined.</summary>
    public static string Joined(this IReadOnlyList<TextPiece> pieces)
    {
        ArgumentNullException.ThrowIfNull(pieces);
        return pieces.Count == 1 ? pieces[0].Text : string.Concat(pieces.Select(piece => piece.Text));
    }

    /// <summary>
    /// Whether the pipeline wrote the whole text, so no message chose any of it. Pass it as <c>writtenInFull</c> when
    /// checking a file the text names (<see cref="ModuleContext.DemandFile"/>), so text from outside on the message's
    /// line can trigger the write without choosing where it goes (lineage-holds.md, Q372).
    /// </summary>
    public static bool WrittenInFull(this IReadOnlyList<TextPiece> pieces)
    {
        ArgumentNullException.ThrowIfNull(pieces);
        return !pieces.Any(piece => piece.FromMessage);
    }

    /// <summary>
    /// Whether the pipeline wrote an address's host and port in full, so no message chose them: everything up to the
    /// first <c>/</c>, <c>?</c> or <c>#</c> after <c>://</c> comes before any piece the message gave, or the message
    /// gave none. <c>https://api.example.com/search?q={msg.Q}</c> is written in full, as far as the host goes;
    /// <c>https://{msg.Host}.example.com/</c> and <c>http://example.com:80{msg.Port}</c> aren't. Pass it as
    /// <c>writtenInFull</c> to <see cref="ModuleContext.DemandEndpoint"/>.
    /// </summary>
    public static bool HostWrittenInFull(this IReadOnlyList<TextPiece> pieces)
    {
        ArgumentNullException.ThrowIfNull(pieces);
        if (pieces.WrittenInFull())
            return true;
        var written = string.Concat(pieces.TakeWhile(piece => !piece.FromMessage).Select(piece => piece.Text));
        var start = written.IndexOf("://", StringComparison.Ordinal);
        return start >= 0 && written.IndexOfAny(['/', '?', '#'], start + 3) >= 0;
    }
}
