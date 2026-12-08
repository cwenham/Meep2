using Meep2.SDK.Messages;

namespace Meep2.SDK.State;

/// <summary>
/// Writes a module's state, for the store to save (state-store.md). An <see cref="IStateEntry{TSelf}"/> writes its
/// fields with it, in order. Times are written in UTC, so they mean the same after a restart.
/// </summary>
public abstract class StateWriter
{
    internal StateWriter()
    {
    }

    /// <summary>Writes nothing in a field's place.</summary>
    public abstract void WriteNull();

    /// <summary>Writes text, or null.</summary>
    public abstract void WriteString(string? value);

    /// <summary>Writes a whole number.</summary>
    public abstract void WriteInt64(long value);

    /// <summary>Writes a whole number.</summary>
    public void WriteInt32(int value) => WriteInt64(value);

    /// <summary>Writes a number.</summary>
    public abstract void WriteDouble(double value);

    /// <summary>Writes true or false.</summary>
    public abstract void WriteBoolean(bool value);

    /// <summary>Writes bytes, or null.</summary>
    public abstract void WriteBytes(ReadOnlySpan<byte> value);

    /// <summary>Writes a time, in UTC, or null.</summary>
    public abstract void WriteUtc(DateTime? value);

    /// <summary>Writes a length of time, or null.</summary>
    public abstract void WriteDuration(TimeSpan? value);

    /// <summary>Writes a GUID.</summary>
    public abstract void WriteGuid(Guid value);

    /// <summary>
    /// Writes a message, or null: its content, its ancestors as stubs, and the content of those the pipeline reads with
    /// <c>fam</c> (Q415). Secret headers are left out, as Record leaves them out. Each is written with its entry, so
    /// it can be read on its own when it's needed.
    /// </summary>
    public abstract void WriteMessage(Message? message);

    /// <summary>Writes a message kept in state, or null: as it was saved if it was, so one never made isn't made now.</summary>
    public abstract void WriteStateMessage(StateMessage? message);

    /// <summary>Writes a value of a type the store knows (<see cref="StateCodec{T}"/>): text, a number, a time, a message, or an <see cref="IStateEntry{TSelf}"/>.</summary>
    public void Write<T>(T value) => StateCodec<T>.Write(this, value);

    /// <summary>Writes a list of values of a type the store knows, or null.</summary>
    public void WriteList<T>(IReadOnlyCollection<T>? values)
    {
        if (values is null)
        {
            WriteNull();
            return;
        }
        StartList(values.Count);
        foreach (var value in values)
            StateCodec<T>.Write(this, value);
        EndList();
    }

    /// <summary>Starts the fields of an entry, which <see cref="EndFields"/> ends.</summary>
    internal abstract void StartFields();

    internal abstract void EndFields();

    internal abstract void StartList(int count);

    internal abstract void EndList();

    /// <summary>Starts an entry: its key, its value or nothing for a deletion, and when it was written.</summary>
    internal abstract void BeginEntry();

    /// <summary>Ends an entry, and says how many bytes it took, the messages it holds included.</summary>
    internal abstract int EndEntry();
}
