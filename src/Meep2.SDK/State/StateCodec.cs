using System.Reflection;
using System.Runtime.CompilerServices;
using Meep2.SDK.Messages;

namespace Meep2.SDK.State;

/// <summary>
/// How a value of type <typeparamref name="T"/> is written into state and read back: text, whole numbers, numbers,
/// booleans, bytes, times, durations, GUIDs, messages, and types that implement <see cref="IStateEntry{TSelf}"/>, and
/// the nullable kinds of those that are values.
/// </summary>
internal static class StateCodec<T>
{
    /// <summary>Writes a value.</summary>
    public static readonly Action<StateWriter, T> Write;

    /// <summary>Reads a value.</summary>
    public static readonly Func<StateReader, T> Read;

    /// <summary>Why the type can't be kept in state, or null if it can.</summary>
    public static readonly string? WhyNot;

    static StateCodec()
    {
        (Write, Read, WhyNot) = Make();
    }

    private static (Action<StateWriter, T>, Func<StateReader, T>, string?) Make()
    {
        var type = typeof(T);
        if (type == typeof(string))
            return (static (w, v) => w.WriteString(Unsafe.As<T, string?>(ref v)), static r => Cast(r.ReadString()), null);
        if (type == typeof(long))
            return (static (w, v) => w.WriteInt64(Unsafe.As<T, long>(ref v)), static r => Cast(r.ReadInt64()), null);
        if (type == typeof(int))
            return (static (w, v) => w.WriteInt64(Unsafe.As<T, int>(ref v)), static r => Cast(r.ReadInt32()), null);
        if (type == typeof(double))
            return (static (w, v) => w.WriteDouble(Unsafe.As<T, double>(ref v)), static r => Cast(r.ReadDouble()), null);
        if (type == typeof(bool))
            return (static (w, v) => w.WriteBoolean(Unsafe.As<T, bool>(ref v)), static r => Cast(r.ReadBoolean()), null);
        if (type == typeof(DateTime))
            return (static (w, v) => w.WriteUtc(Unsafe.As<T, DateTime>(ref v)), static r => Cast(r.ReadUtc() ?? default), null);
        if (type == typeof(TimeSpan))
            return (static (w, v) => w.WriteDuration(Unsafe.As<T, TimeSpan>(ref v)), static r => Cast(r.ReadDuration() ?? default), null);
        if (type == typeof(Guid))
            return (static (w, v) => w.WriteGuid(Unsafe.As<T, Guid>(ref v)), static r => Cast(r.ReadGuid()), null);
        if (type == typeof(byte[]))
            return (static (w, v) => Bytes(w, Unsafe.As<T, byte[]?>(ref v)), static r => Cast(r.ReadBytes()), null);
        if (type == typeof(long?))
            return (static (w, v) => Nullable(w, Unsafe.As<T, long?>(ref v), static (w, x) => w.WriteInt64(x)), static r => Cast(r.IsNull ? Null<long>(r) : r.ReadInt64()), null);
        if (type == typeof(int?))
            return (static (w, v) => Nullable(w, Unsafe.As<T, int?>(ref v), static (w, x) => w.WriteInt64(x)), static r => Cast(r.IsNull ? Null<int>(r) : r.ReadInt32()), null);
        if (type == typeof(double?))
            return (static (w, v) => Nullable(w, Unsafe.As<T, double?>(ref v), static (w, x) => w.WriteDouble(x)), static r => Cast(r.IsNull ? Null<double>(r) : r.ReadDouble()), null);
        if (type == typeof(bool?))
            return (static (w, v) => Nullable(w, Unsafe.As<T, bool?>(ref v), static (w, x) => w.WriteBoolean(x)), static r => Cast(r.IsNull ? Null<bool>(r) : r.ReadBoolean()), null);
        if (type == typeof(DateTime?))
            return (static (w, v) => w.WriteUtc(Unsafe.As<T, DateTime?>(ref v)), static r => Cast(r.ReadUtc()), null);
        if (type == typeof(TimeSpan?))
            return (static (w, v) => w.WriteDuration(Unsafe.As<T, TimeSpan?>(ref v)), static r => Cast(r.ReadDuration()), null);
        if (type == typeof(Guid?))
            return (static (w, v) => Nullable(w, Unsafe.As<T, Guid?>(ref v), static (w, x) => w.WriteGuid(x)), static r => Cast(r.IsNull ? Null<Guid>(r) : r.ReadGuid()), null);
        if (type == typeof(StateMessage))
            return (static (w, v) => w.WriteStateMessage((StateMessage?)(object?)v), static r => (T)(object?)r.ReadStateMessage()!, null);
        if (typeof(Message).IsAssignableFrom(type))
            return (static (w, v) => w.WriteMessage((Message?)(object?)v), static r => Message(r), null);
        if (type.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IStateEntry<>) && i.GetGenericArguments()[0] == type))
        {
            var entry = typeof(EntryCodec<>).MakeGenericType(type);
            var write = (Action<StateWriter, T>)entry.GetMethod(nameof(EntryCodec<>.Write), BindingFlags.Public | BindingFlags.Static)!.CreateDelegate(typeof(Action<StateWriter, T>));
            var read = (Func<StateReader, T>)entry.GetMethod(nameof(EntryCodec<>.Read), BindingFlags.Public | BindingFlags.Static)!.CreateDelegate(typeof(Func<StateReader, T>));
            return (write, read, null);
        }
        var why = $"{type.Name} can't be kept in state: it isn't text, a number, a time, a GUID, bytes, a message or a StateMessage, and doesn't implement IStateEntry<{type.Name}>.";
        return ((_, _) => throw new NotSupportedException(why), _ => throw new NotSupportedException(why), why);
    }

    private static T Cast<TValue>(TValue value) => Unsafe.As<TValue, T>(ref value);

    private static TValue? Null<TValue>(StateReader reader)
        where TValue : struct
    {
        reader.Skip();
        return null;
    }

    private static void Nullable<TValue>(StateWriter writer, TValue? value, Action<StateWriter, TValue> write)
        where TValue : struct
    {
        if (value is { } some)
            write(writer, some);
        else
            writer.WriteNull();
    }

    private static void Bytes(StateWriter writer, byte[]? value)
    {
        if (value is null)
            writer.WriteNull();
        else
            writer.WriteBytes(value);
    }

    private static T Message(StateReader reader)
    {
        var message = reader.ReadMessage();
        return message is null or T
            ? (T)(object?)message!
            : throw new InvalidCastException($"The saved message is a {message.GetType().Name}, not a {typeof(T).Name}.");
    }
}

/// <summary>Writes and reads a type that implements <see cref="IStateEntry{TSelf}"/>, as an entry's fields.</summary>
internal static class EntryCodec<TEntry>
    where TEntry : IStateEntry<TEntry>
{
    public static void Write(StateWriter writer, TEntry value)
    {
        if (value is null)
        {
            writer.WriteNull();
            return;
        }
        writer.StartFields();
        value.Write(writer);
        writer.EndFields();
    }

    public static TEntry Read(StateReader reader)
    {
        if (reader.IsNull)
        {
            reader.Skip();
            return default!;
        }
        reader.StartFields();
        var value = TEntry.Read(reader);
        reader.EndFields();
        return value;
    }
}
