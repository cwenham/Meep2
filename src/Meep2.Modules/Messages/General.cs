using System.Text;
using System.Text.Json;
using Meep2.SDK.Messages;
using Meep2.SDK.Tables;

namespace Meep2.Modules;

/// <summary>What <see cref="Interval"/> emits each time it fires.</summary>
/// <param name="Count">The tick's number: how many times Interval has fired, counting from 1, or from its <c>count-start</c>.</param>
[Table("Ticks")]
public sealed record Tick(long Count) : Message
{
    /// <summary>The text given with Interval's <c>payload</c> parameter, if any.</summary>
    public string? Payload { get; init; }
}

/// <summary>Plain text, such as a message sent into a running pipeline as a test (Q72).</summary>
/// <param name="Text">The text.</param>
[Table("Texts")]
public sealed record TextMessage(string Text) : Message, IHasText;

/// <summary>The contents of a text file, as <see cref="Read"/> emits it.</summary>
/// <param name="Path">The full path of the file.</param>
/// <param name="Text">What the file contains.</param>
[Table("Files")]
public sealed record FileText([property: Indexed] string Path, string Text) : Message, IHasText, IHasPath;

/// <summary>
/// What <see cref="Watch"/> emits for a file it watches: one it found when it started, or one created, changed or
/// deleted since (watch.md, Q469).
/// </summary>
/// <param name="Path">The file's full path.</param>
/// <param name="Event"><c>Found</c>, <c>Created</c>, <c>Changed</c> or <c>Deleted</c>.</param>
/// <param name="Size">Its size in bytes; for a deleted file, the size it had when last seen.</param>
/// <param name="Modified">When it last changed, in UTC; for a deleted file, as last seen.</param>
[Table("FileEvents")]
public sealed record FileEvent([property: Indexed] string Path, string Event, long Size, DateTimeOffset Modified) : Message, IHasPath
{
    /// <summary>Its path from the folder Watch watches, with <c>/</c> between folders, as in <c>notes/today.md</c>.</summary>
    public required string Relative { get; init; }

    /// <summary>Its name, without the folders, as in <c>today.md</c>.</summary>
    public string Name => System.IO.Path.GetFileName(Path);

    /// <summary>Whether it was found when Watch started, rather than changed since.</summary>
    public bool IsFound => Event == FileEvents.Found;

    /// <summary>Whether it's gone.</summary>
    public bool IsDeleted => Event == FileEvents.Deleted;
}

/// <summary>The events a <see cref="FileEvent"/> can be.</summary>
public static class FileEvents
{
    /// <summary>There when Watch started, with <c>existing=true</c>.</summary>
    public const string Found = "Found";

    /// <summary>New since Watch started, or new again after it was deleted, or moved or renamed in.</summary>
    public const string Created = "Created";

    /// <summary>Its size or time of last change are different.</summary>
    public const string Changed = "Changed";

    /// <summary>Gone, or moved or renamed away.</summary>
    public const string Deleted = "Deleted";
}

/// <summary>
/// What Classify emits: the class a message most likely belongs to, and how likely. Its parent is the message that
/// was classified, so <c>fam</c> reaches it. When the tree hasn't learned enough to classify it, <see cref="Class"/>
/// is null and <see cref="Score"/> is 0 (Q144).
/// </summary>
/// <param name="Tree">The classification tree that was used, as named in the pipeline.</param>
/// <param name="Class">The class with the highest score, such as "Science", or null if the message is unclassified.</param>
/// <param name="Score">
/// The probability, from 0 to 1, that the text belongs to <paramref name="Class"/> rather than another class the tree
/// knows, or the classes given with <c>against</c>. Naive Bayes is overconfident, so scores near 1 are common on long
/// texts; compare them with care.
/// </param>
/// <param name="Text">The text that was classified.</param>
[Table("Classified")]
public sealed record ClassifiedMessage(string Tree, [property: Indexed] string? Class, double Score, string Text) : Message, IHasText
{
    /// <summary>Whether a class was found.</summary>
    public bool IsClassified => Class is not null;

    /// <summary>
    /// Every class that was scored, with its probability. Without <c>against</c> they add up to 1; with it, each is
    /// that class's probability against the <c>against</c> classes alone.
    /// </summary>
    public IReadOnlyDictionary<string, double> Scores { get; init; } = new Dictionary<string, double>();

    /// <summary>Prints the tree, the class and the score, leaving out the text.</summary>
    protected override bool PrintMembers(StringBuilder builder)
    {
        base.PrintMembers(builder);
        builder.Append(", Tree = ").Append(Tree)
            .Append(", Class = ").Append(Class)
            .Append(", Score = ").Append(Score.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture));
        return true;
    }
}

/// <summary>
/// A piece of JSON, as <see cref="ExtractJson"/> emits it. In Meeplang its members are read by name for each message, as
/// in <c>msg.minutesAway</c>. A member of the JSON comes before the message's own of the same name, so <c>msg.Id</c> on
/// <c>{"Id": 7}</c> is 7 (sql.md, Q768); its whole text is still <c>{msg}</c>.
/// </summary>
/// <param name="Value">The JSON value.</param>
[Table("Json")]
[DynamicMembersFirst]
public sealed record JsonMessage(JsonElement Value) : Message, IHasText, IHasDynamicMembers
{
    /// <summary>A string's own text, or the JSON for anything else.</summary>
    public string Text => Value.ValueKind == JsonValueKind.String ? Value.GetString()! : Value.GetRawText();

    /// <summary>Reads a member of a JSON object by name. Names are case-sensitive, as in JSON.</summary>
    public bool TryGetMember(string name, out object? value)
    {
        if (Value.ValueKind == JsonValueKind.Object && Value.TryGetProperty(name, out var member))
        {
            value = member;
            return true;
        }
        value = null;
        return false;
    }

    /// <summary>The names of a JSON object's members, or none for any other JSON.</summary>
    IEnumerable<string> IHasDynamicMembers.MemberNames =>
        Value.ValueKind == JsonValueKind.Object ? Value.EnumerateObject().Select(p => p.Name) : [];

    /// <summary>Prints the JSON.</summary>
    protected override bool PrintMembers(StringBuilder builder)
    {
        base.PrintMembers(builder);
        builder.Append(", Value = ").Append(Value.GetRawText());
        return true;
    }
}

/// <summary>An item from a book in the library, as <see cref="Enumerate"/> emits it.</summary>
/// <param name="Book">The book's name, as the library spells it.</param>
/// <param name="Index">The item's place in the book, counting from 0.</param>
/// <param name="Text">The item.</param>
[Table("BookItems")]
public sealed record BookItem([property: Indexed] string Book, long Index, string Text) : Message, IHasText;
