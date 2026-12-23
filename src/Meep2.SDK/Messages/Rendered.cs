using System.Text;
using Meep2.SDK.Tables;

namespace Meep2.SDK.Messages;

/// <summary>
/// Text a template made, with its media type, as <c>Render</c> emits it: <c>text/plain</c>, <c>text/markdown</c>,
/// <c>text/html</c>, <c>image/svg+xml</c> and the like. A module that sends or saves it can use the media type as it is.
/// </summary>
/// <param name="Text">The text.</param>
/// <param name="ContentType">Its media type.</param>
[Table("Rendered")]
public sealed record Rendered(string Text, string ContentType) : Message, IHasText, IHasBody
{
    /// <inheritdoc/>
    string? IHasBody.ContentType => ContentType;

    /// <inheritdoc/>
    public bool IsStreamed => false;

    /// <inheritdoc/>
    public Stream OpenBody() => new MemoryStream(Encoding.UTF8.GetBytes(Text), writable: false);
}
