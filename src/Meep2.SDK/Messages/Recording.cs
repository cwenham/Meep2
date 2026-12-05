using System.Text;

namespace Meep2.SDK.Messages;

/// <summary>
/// A message type that writes and reads its own content for a recording, instead of having its constructor's
/// parameters and its public <c>init</c> properties read and set by reflection (record-replay.md, Q429). A type
/// needs it when what it holds can only be made again one way, as a <see cref="Security.Credential"/> is made from the
/// bytes it was parsed from.
/// </summary>
/// <remarks>
/// Only the content is the type's to write: the message's ID, <see cref="Message.Created"/>, emitter, expiry and parents
/// are written for every message by the codec. Write each field once, by a name that doesn't change between versions of
/// the type; a reader meets fields from older versions, and should give a missing field a default rather than fail.
/// </remarks>
/// <typeparam name="TSelf">The message type itself.</typeparam>
public interface IRecordable<TSelf>
    where TSelf : Message, IRecordable<TSelf>
{
    /// <summary>Writes the message's content as named fields.</summary>
    static abstract void Write(TSelf message, RecordWriter writer);

    /// <summary>
    /// Makes the message again from the fields <see cref="Write"/> wrote. Throw <see cref="FormatException"/>, saying
    /// why, if they don't make one: the message is then replayed as a stub that says so.
    /// </summary>
    static abstract TSelf Read(RecordReader reader);
}

/// <summary>Where an <see cref="IRecordable{TSelf}"/> message writes its content: named fields, each a value.</summary>
public abstract class RecordWriter
{
    internal RecordWriter()
    {
    }

    /// <summary>
    /// Writes a field. The value can be text, a number (<see cref="Numbers.BigDecimal"/> too), a boolean, bytes, a time,
    /// a <see cref="Guid"/>, an enum, a list, a dictionary, a <see cref="System.Text.Json.JsonElement"/>, a record of
    /// those, or a message, which is written as a reference to an entry of its own. Null is written as null.
    /// </summary>
    public abstract void Write(string field, object? value);
}

/// <summary>What an <see cref="IRecordable{TSelf}"/> message reads its content from: the fields its <c>Write</c> wrote.</summary>
public abstract class RecordReader
{
    internal RecordReader()
    {
    }

    /// <summary>Whether the recording has the field.</summary>
    public abstract bool Has(string field);

    /// <summary>
    /// Reads a field as <typeparamref name="T"/>, or its default if the recording doesn't have it or its value isn't
    /// one. A message field reads as the message it refers to.
    /// </summary>
    public abstract T? Read<T>(string field);

    /// <summary>Reads a field that must be there.</summary>
    /// <exception cref="FormatException">The recording doesn't have the field, or its value isn't a <typeparamref name="T"/>.</exception>
    public T Need<T>(string field) =>
        Read<T>(field) ?? throw new FormatException($"The recording has no {field} that's a {typeof(T).Name}.");

    /// <summary>
    /// Whether the recording was signed by a daemon trusted here, so it vouches for what can't be checked again: that
    /// a connection's challenge was issued, and that a TLS handshake proved a certificate (Q436).
    /// </summary>
    internal virtual bool VouchedFor => false;
}

/// <summary>
/// An exception as a recording kept it: its type's name, its message and its stack trace, as text (Q440). A replayed
/// <see cref="ErrorMessage"/> carries one in place of the exception it had, and it prints as that one did.
/// </summary>
public sealed class RecordedException : Exception
{
    private readonly string? _stackTrace;

    /// <summary>Makes one from what a recording kept.</summary>
    /// <param name="typeName">The full name of the exception's type, such as <c>System.IO.IOException</c>.</param>
    /// <param name="message">Its message.</param>
    /// <param name="stackTrace">Its stack trace, or null.</param>
    /// <param name="inner">The exception inside it, as recorded, or null.</param>
    public RecordedException(string typeName, string message, string? stackTrace, RecordedException? inner = null)
        : base(message, inner)
    {
        ArgumentNullException.ThrowIfNull(typeName);
        TypeName = typeName;
        _stackTrace = stackTrace;
    }

    /// <summary>The full name of the recorded exception's type.</summary>
    public string TypeName { get; }

    /// <summary>The recorded exception's stack trace.</summary>
    public override string? StackTrace => _stackTrace;

    /// <summary>Prints as the recorded exception did: its type and message, any inner exception, then its stack trace.</summary>
    public override string ToString()
    {
        var text = new StringBuilder(TypeName);
        if (Message.Length > 0)
            text.Append(": ").Append(Message);
        if (InnerException is { } inner)
            text.Append(" ---> ").Append(inner).AppendLine().Append("   --- End of inner exception stack trace ---");
        if (_stackTrace is { Length: > 0 })
            text.AppendLine().Append(_stackTrace);
        return text.ToString();
    }
}
