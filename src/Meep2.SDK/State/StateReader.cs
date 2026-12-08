using Meep2.SDK.Messages;

namespace Meep2.SDK.State;

/// <summary>
/// Reads a module's state back, as <see cref="StateWriter"/> wrote it (state-store.md). An
/// <see cref="IStateEntry{TSelf}"/> reads its fields in the order it wrote them. Past the last field written, each read
/// gives its type's default, so a later version of a verb can add fields at the end and still read old state.
/// </summary>
public abstract class StateReader
{
    internal StateReader()
    {
    }

    /// <summary>Whether there's another field to read in the entry being read.</summary>
    public abstract bool HasMore { get; }

    /// <summary>Whether the next field is null, without reading it.</summary>
    public abstract bool IsNull { get; }

    /// <summary>Reads text, or null.</summary>
    public abstract string? ReadString();

    /// <summary>Reads a whole number.</summary>
    public abstract long ReadInt64();

    /// <summary>Reads a whole number.</summary>
    public int ReadInt32() => checked((int)ReadInt64());

    /// <summary>Reads a number.</summary>
    public abstract double ReadDouble();

    /// <summary>Reads true or false.</summary>
    public abstract bool ReadBoolean();

    /// <summary>Reads bytes, or null.</summary>
    public abstract byte[]? ReadBytes();

    /// <summary>Reads a time, in UTC, or null.</summary>
    public abstract DateTime? ReadUtc();

    /// <summary>Reads a length of time, or null.</summary>
    public abstract TimeSpan? ReadDuration();

    /// <summary>Reads a GUID.</summary>
    public abstract Guid ReadGuid();

    /// <summary>
    /// Reads a message, or null, with its family as it was written: its ancestors as stubs, except those the pipeline
    /// reads with <c>fam</c>. A type that isn't loaded any more comes back as a recorded message (Q429).
    /// </summary>
    public abstract Message? ReadMessage();

    /// <summary>
    /// Reads a message, or null, without making it: it's made when <see cref="StateMessage.Value"/> is first read, and
    /// written back as it was if it never is.
    /// </summary>
    public abstract StateMessage? ReadStateMessage();

    /// <summary>Skips a field.</summary>
    public abstract void Skip();

    /// <summary>Reads a value of a type the store knows (<see cref="StateCodec{T}"/>).</summary>
    public T Read<T>() => StateCodec<T>.Read(this);

    /// <summary>Reads a list of values of a type the store knows, or null.</summary>
    public T[]? ReadList<T>()
    {
        if (!HasMore)
            return null;
        if (IsNull)
        {
            Skip();
            return null;
        }
        var count = StartList();
        var values = new T[count];
        for (var i = 0; i < count; i++)
            values[i] = StateCodec<T>.Read(this);
        EndList();
        return values;
    }

    /// <summary>Starts reading an entry's fields, which <see cref="EndFields"/> ends, skipping any not read.</summary>
    internal abstract void StartFields();

    internal abstract void EndFields();

    internal abstract int StartList();

    internal abstract void EndList();

    /// <summary>Starts reading an entry: its key, its value or nothing for a deletion, and when it was written.</summary>
    internal abstract void BeginEntry();

    /// <summary>Ends reading an entry, and says how many bytes it took.</summary>
    internal abstract int EndEntry();
}
