namespace Meep2.SDK.Messages;

/// <summary>A message whose content can be read as text, such as an HTTP response or a file.</summary>
public interface IHasText
{
    /// <summary>The content as text.</summary>
    string Text { get; }
}

/// <summary>
/// A message whose text can be read without making a string of it, as a piece <c>Extract</c> cut from a larger text,
/// which refers to that text rather than copying it (extract.md, Q665). A module that can work on a span of characters
/// should read <see cref="TextMemory"/>; <see cref="IHasText.Text"/> makes a string of it the first time it's read.
/// </summary>
/// <remarks>Implement it explicitly, so it isn't a member pipelines see, or one the codec writes.</remarks>
public interface IHasTextMemory : IHasText
{
    /// <summary>The text, as characters that may belong to a larger text.</summary>
    ReadOnlyMemory<char> TextMemory { get; }
}

/// <summary>
/// A message whose values can be read by position as well as by name, as <c>msg[0]</c>: a CSV row's fields, or a
/// regular expression's groups. Like <see cref="IHasDynamicMembers"/>, they're read for each message, not checked when
/// the pipeline loads.
/// </summary>
public interface IHasDynamicElements
{
    /// <summary>Reads a value by position, counting from 0. Returns false if there's none there.</summary>
    bool TryGetElement(int position, out object? value);
}

/// <summary>A message with a body of bytes, such as an HTTP request or response.</summary>
/// <remarks>
/// Bodies are read into memory by default, up to a size limit. A streamed body is left unread instead, so a large
/// one can be passed on without holding it all in memory, and only one module can read it (Q51).
/// </remarks>
public interface IHasBody
{
    /// <summary>The body's media type, such as <c>application/json</c>, if it's known.</summary>
    string? ContentType { get; }

    /// <summary>Whether the body was left unread, to be read once.</summary>
    bool IsStreamed { get; }

    /// <summary>
    /// Opens the body to read. A body in memory can be opened any number of times. A streamed body can only be
    /// opened once, by one module; after that this throws <see cref="InvalidOperationException"/>.
    /// </summary>
    Stream OpenBody();
}

/// <summary>
/// A message that is an HTTP request, as Listen's HTTP inflection emits: what <c>Verify</c> needs to check a signature
/// over the request (HTTP Message Signatures, RFC 9421), since the request's own type is in the core modules.
/// </summary>
public interface IHttpRequest : IHasBody
{
    /// <summary>The method, such as GET or POST.</summary>
    string Method { get; }

    /// <summary>The whole address that was requested, as the client gave it.</summary>
    string Url { get; }

    /// <summary>The request headers. Names are case-insensitive; repeated headers are joined with commas.</summary>
    IReadOnlyDictionary<string, string> Headers { get; }
}

/// <summary>A message about a file, such as a file's contents.</summary>
public interface IHasPath
{
    /// <summary>The file's path.</summary>
    string Path { get; }
}

/// <summary>
/// A message whose members are only known when it arrives, such as a generic JSON message. Meeplang reads its
/// members by name for each message, instead of checking them when the pipeline loads.
/// </summary>
public interface IHasDynamicMembers
{
    /// <summary>Reads a member by name. Returns false if the message has no member with that name.</summary>
    bool TryGetMember(string name, out object? value);

    /// <summary>
    /// The names of the members it has, for a script to iterate over them. None unless the message says; it should
    /// list what <see cref="TryGetMember"/> finds.
    /// </summary>
    IEnumerable<string> MemberNames => [];
}

/// <summary>
/// On a message whose members are only known when it arrives (<see cref="IHasDynamicMembers"/>), says that a member it
/// has by name wins, in expressions, over a typed member of the same name, such as the <c>Id</c> and <c>Created</c>
/// every message has: a row read from a table whose <c>Id</c> column holds a stored message's ID gives that ID as
/// <c>msg.Id</c>, not its own (sql.md, Q768). Where it has no member of the name, the typed member is read. Without
/// it, typed members win.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class DynamicMembersFirstAttribute : Attribute;
