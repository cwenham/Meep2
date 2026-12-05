using System.Collections;
using System.Formats.Cbor;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Numbers;

namespace Meep2.Codec;

/// <summary>
/// Writes the values a message's fields hold as CBOR: numbers, text and bytes (cut at <c>bodies=</c>), times, JSON,
/// exceptions, dictionaries (with <c>redact=</c>'s keys left out), lists, and records by their fields under the
/// segment's table of types. A message held as a value is written as a reference to its entry, which
/// <paramref name="entryOf"/> finds.
/// </summary>
/// <param name="options">What's cut and left out.</param>
/// <param name="types">The segment's table of types, which records are written under.</param>
/// <param name="modules">The segment's table of modules, which a module held as a value is written as a number in.</param>
/// <param name="entryOf">The entry a message was written as with its content, or null if it hasn't been.</param>
internal sealed class ValueWriter(WriteOptions options, TypeTable types, ModuleTable modules, Func<Message, int?> entryOf)
{
    /// <summary>Writes <paramref name="value"/>, <paramref name="depth"/> deep in the entry it belongs to.</summary>
    /// <exception cref="NeedsEntryException">It holds a message that isn't written with its content yet.</exception>
    public void Write(CborWriter w, object? value, int depth)
    {
        if (depth > CodecLimits.Default.MaxDepth)
            throw new InvalidOperationException($"its values nest more than {CodecLimits.Default.MaxDepth} deep");
        switch (value)
        {
            case null:
                w.WriteNull();
                return;
            case string text:
                WriteText(w, text);
                return;
            case bool flag:
                w.WriteBoolean(flag);
                return;
            case int or long or short or sbyte:
                w.WriteInt64(Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture));
                return;
            case byte or ushort or uint or ulong:
                w.WriteUInt64(Convert.ToUInt64(value, System.Globalization.CultureInfo.InvariantCulture));
                return;
            case double real:
                w.WriteDouble(real);
                return;
            case float single:
                w.WriteSingle(single);
                return;
            case Half half:
                w.WriteHalf(half);
                return;
            case char letter:
                w.WriteTextString(letter.ToString());
                return;
            case decimal number:
                WriteDecimal(w, number);
                return;
            case BigDecimal big:
                WriteDecimalFraction(w, big.Exponent, big.Significand);
                return;
            case BigInteger integer:
                if (integer >= long.MinValue && integer <= long.MaxValue)
                    w.WriteInt64((long)integer);
                else
                    w.WriteBigInteger(integer);
                return;
            case DateTime time:
                w.WriteTag((CborTag)Tags.Time);
                if (time.Kind == DateTimeKind.Utc)
                {
                    w.WriteInt64(time.Ticks);
                }
                else
                {
                    w.WriteStartArray(2);
                    w.WriteInt64(time.Ticks);
                    w.WriteInt32((int)time.Kind);
                    w.WriteEndArray();
                }
                return;
            case DateTimeOffset offset:
                w.WriteTag((CborTag)Tags.TimeOffset);
                w.WriteStartArray(2);
                w.WriteInt64(offset.UtcTicks);
                w.WriteInt32((int)offset.Offset.TotalMinutes);
                w.WriteEndArray();
                return;
            case TimeSpan span:
                w.WriteTag((CborTag)Tags.Duration);
                w.WriteInt64(span.Ticks);
                return;
            case DateOnly date:
                w.WriteTextString(date.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
                return;
            case TimeOnly timeOfDay:
                w.WriteTextString(timeOfDay.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
                return;
            case Guid id:
                WriteGuid(w, id);
                return;
            case Enum named:
                w.WriteTextString(named.ToString());
                return;
            case ReadOnlyMemory<byte> bytes:
                WriteBytes(w, bytes.Span);
                return;
            case Memory<byte> bytes:
                WriteBytes(w, bytes.Span);
                return;
            case byte[] bytes:
                WriteBytes(w, bytes);
                return;
            case ArraySegment<byte> bytes:
                WriteBytes(w, bytes);
                return;
            case JsonElement json:
                w.WriteTag((CborTag)Tags.Json);
                WriteJson(w, json, depth + 1);
                return;
            case Message message:
                var entry = entryOf(message) ?? throw new NeedsEntryException(message);
                w.WriteTag((CborTag)Tags.Entry);
                w.WriteInt32(entry);
                return;
            case ModuleInfo module:
                w.WriteTag((CborTag)Tags.Module);
                w.WriteInt32(modules.IndexOf(module));
                return;
            case Exception exception:
                WriteException(w, exception, depth);
                return;
            case CutValue cut:
                w.WriteTag((CborTag)Tags.Cut);
                w.WriteStartArray(3);
                Write(w, cut.Kept, depth + 1);
                w.WriteInt64(cut.Length);
                w.WriteByteString(cut.Sha256.Span);
                w.WriteEndArray();
                return;
            case Uri or Version or System.Net.IPAddress or System.Net.EndPoint:
                w.WriteTextString(value.ToString()!);
                return;
        }
        if (Shape.IsLive(value.GetType()))
        {
            w.WriteNull(); // a live object in a list, such as a hold: nothing that means anything outside this process
            return;
        }
        if (Pairs(value) is { } pairs)
        {
            WriteMap(w, pairs, depth);
            return;
        }
        if (value is IEnumerable items)
        {
            WriteList(w, items, depth);
            return;
        }
        WriteObject(w, value, depth);
    }

    private void WriteText(CborWriter w, string text)
    {
        var limit = options.Bodies;
        if (text.Length <= limit / 3 || Encoding.UTF8.GetByteCount(text) <= limit)
        {
            w.WriteTextString(text);
            return;
        }
        var bytes = Encoding.UTF8.GetBytes(text);
        var keep = (int)Math.Min(limit, bytes.Length);
        while (keep > 0 && (bytes[keep] & 0xC0) == 0x80)
            keep--; // don't cut a character in two
        w.WriteTag((CborTag)Tags.Cut);
        w.WriteStartArray(3);
        w.WriteTextString(Encoding.UTF8.GetString(bytes, 0, keep));
        w.WriteInt64(bytes.Length);
        w.WriteByteString(SHA256.HashData(bytes));
        w.WriteEndArray();
    }

    private void WriteBytes(CborWriter w, ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length <= options.Bodies)
        {
            w.WriteByteString(bytes);
            return;
        }
        w.WriteTag((CborTag)Tags.Cut);
        w.WriteStartArray(3);
        w.WriteByteString(bytes[..(int)options.Bodies]);
        w.WriteInt64(bytes.Length);
        w.WriteByteString(SHA256.HashData(bytes));
        w.WriteEndArray();
    }

    public static void WriteGuid(CborWriter w, Guid id)
    {
        Span<byte> bytes = stackalloc byte[16];
        id.TryWriteBytes(bytes, bigEndian: true, out _);
        w.WriteTag((CborTag)Tags.Uuid);
        w.WriteByteString(bytes);
    }

    private static void WriteDecimal(CborWriter w, decimal number)
    {
        Span<int> bits = stackalloc int[4];
        decimal.GetBits(number, bits);
        var scale = (bits[3] >> 16) & 0xFF;
        var mantissa = ((BigInteger)(uint)bits[2] << 64) | ((BigInteger)(uint)bits[1] << 32) | (uint)bits[0];
        if (bits[3] < 0)
            mantissa = -mantissa;
        WriteDecimalFraction(w, -scale, mantissa);
    }

    private static void WriteDecimalFraction(CborWriter w, int exponent, BigInteger mantissa)
    {
        w.WriteTag(CborTag.DecimalFraction);
        w.WriteStartArray(2);
        w.WriteInt32(exponent);
        if (mantissa >= long.MinValue && mantissa <= long.MaxValue)
            w.WriteInt64((long)mantissa);
        else
            w.WriteBigInteger(mantissa);
        w.WriteEndArray();
    }

    private void WriteJson(CborWriter w, JsonElement json, int depth)
    {
        if (depth > CodecLimits.Default.MaxDepth)
            throw new InvalidOperationException($"its JSON nests more than {CodecLimits.Default.MaxDepth} deep");
        switch (json.ValueKind)
        {
            case JsonValueKind.Object:
                w.WriteStartMap(null);
                foreach (var property in json.EnumerateObject())
                {
                    w.WriteTextString(property.Name);
                    WriteJson(w, property.Value, depth + 1);
                }
                w.WriteEndMap();
                break;
            case JsonValueKind.Array:
                w.WriteStartArray(json.GetArrayLength());
                foreach (var item in json.EnumerateArray())
                    WriteJson(w, item, depth + 1);
                w.WriteEndArray();
                break;
            case JsonValueKind.String:
                WriteText(w, json.GetString()!);
                break;
            case JsonValueKind.Number:
                if (json.TryGetInt64(out var whole))
                    w.WriteInt64(whole);
                else if (json.TryGetDecimal(out var number))
                    WriteDecimal(w, number);
                else if (BigDecimal.TryParse(json.GetRawText(), System.Globalization.CultureInfo.InvariantCulture, out var big))
                    WriteDecimalFraction(w, big.Exponent, big.Significand);
                else
                    w.WriteDouble(json.GetDouble());
                break;
            case JsonValueKind.True:
                w.WriteBoolean(true);
                break;
            case JsonValueKind.False:
                w.WriteBoolean(false);
                break;
            default:
                w.WriteNull();
                break;
        }
    }

    private void WriteException(CborWriter w, Exception exception, int depth)
    {
        w.WriteTag((CborTag)Tags.Exception);
        w.WriteStartArray(4);
        w.WriteTextString(exception is RecordedException recorded ? recorded.TypeName : exception.GetType().FullName ?? exception.GetType().Name);
        WriteText(w, exception.Message);
        if (exception.StackTrace is { } trace)
            WriteText(w, trace);
        else
            w.WriteNull();
        if (exception.InnerException is { } inner && depth < 8)
            WriteException(w, inner, depth + 1);
        else
            w.WriteNull();
        w.WriteEndArray();
    }

    private void WriteMap(CborWriter w, (IEnumerable<KeyValuePair<object?, object?>> Pairs, bool Folded) map, int depth)
    {
        if (map.Folded)
            w.WriteTag((CborTag)Tags.FoldedKeys);
        w.WriteStartMap(null);
        foreach (var (key, item) in map.Pairs)
        {
            Write(w, key, depth + 1);
            if (key is string name && options.Redact.Contains(name))
                w.WriteTextString(LeftOut.Text);
            else
                Write(w, item, depth + 1);
        }
        w.WriteEndMap();
    }

    private void WriteList(CborWriter w, IEnumerable items, int depth)
    {
        w.WriteStartArray(items is ICollection collection ? collection.Count : null);
        foreach (var item in items)
            Write(w, item, depth + 1);
        w.WriteEndArray();
    }

    // A record that isn't a message: its fields by number, under its type in the table; or its text, if it has none.
    private void WriteObject(CborWriter w, object value, int depth)
    {
        var type = value.GetType();
        var shape = Shape.Of(type);
        if (shape.Fields.Length == 0)
        {
            w.WriteTextString(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? "");
            return;
        }
        var index = types.IndexOf(type, shape);
        w.WriteTag((CborTag)Tags.Object);
        w.WriteStartArray(2);
        w.WriteInt32(index);
        var entry = types.Entries[index];
        w.WriteStartMap(shape.Fields.Length);
        foreach (var field in shape.Fields)
        {
            w.WriteInt32(entry.Number(field.Name));
            Write(w, field.Property.GetValue(value), depth + 1);
        }
        w.WriteEndMap();
        w.WriteEndArray();
    }

    // A dictionary's pairs, and whether its keys ignore case; or null if it isn't one.
    private static (IEnumerable<KeyValuePair<object?, object?>>, bool)? Pairs(object value)
    {
        if (value is IEnumerable<KeyValuePair<string, string>> strings)
            return (strings.Select(p => new KeyValuePair<object?, object?>(p.Key, p.Value)), Folded(value));
        if (value is IDictionary dictionary)
            return (Entries(dictionary), Folded(value));
        var reader = s_pairReaders.GetValue(value.GetType(), PairReader.For);
        return reader.IsDictionary ? (reader.Read(value), Folded(value)) : null;
    }

    private static IEnumerable<KeyValuePair<object?, object?>> Entries(IDictionary dictionary)
    {
        var entries = dictionary.GetEnumerator();
        while (entries.MoveNext())
            yield return new(entries.Key, entries.Value);
    }

    // Whether a dictionary's comparer ignores case, as HTTP headers' does.
    private static bool Folded(object dictionary)
    {
        var comparer = s_comparers.GetValue(dictionary.GetType(), static t =>
            new ComparerReader(t.GetProperty("Comparer") ?? t.GetProperty("KeyComparer"))).Read(dictionary);
        return comparer is IEqualityComparer<string?> strings
            && ((StringComparer.IsWellKnownOrdinalComparer(strings, out var ignoreCase) && ignoreCase)
                || (StringComparer.IsWellKnownCultureAwareComparer(strings, out _, out var options) && options.HasFlag(System.Globalization.CompareOptions.IgnoreCase)));
    }

    private static readonly ConditionalWeakTable<Type, PairReader> s_pairReaders = new();
    private static readonly ConditionalWeakTable<Type, ComparerReader> s_comparers = new();

    private sealed class ComparerReader(PropertyInfo? property)
    {
        public object? Read(object dictionary) => property?.GetValue(dictionary);
    }

    // Reads the pairs of a type that's enumerable as key-value pairs, without knowing its types at compile time.
    private sealed class PairReader
    {
        private readonly PropertyInfo? _key;
        private readonly PropertyInfo? _value;

        private PairReader(PropertyInfo? key, PropertyInfo? value)
        {
            _key = key;
            _value = value;
        }

        public bool IsDictionary => _key is not null;

        public static PairReader For(Type type)
        {
            var pair = type.GetInterfaces()
                .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>)
                    && i.GetGenericArguments()[0] is { IsGenericType: true } item && item.GetGenericTypeDefinition() == typeof(KeyValuePair<,>))
                ?.GetGenericArguments()[0];
            return new PairReader(pair?.GetProperty("Key"), pair?.GetProperty("Value"));
        }

        public IEnumerable<KeyValuePair<object?, object?>> Read(object value)
        {
            foreach (var pair in (IEnumerable)value)
                yield return new(_key!.GetValue(pair), _value!.GetValue(pair));
        }
    }
}

/// <summary>A message held further in than a segment looks ahead, which has to be written before the entry that holds it.</summary>
internal sealed class NeedsEntryException(Message message) : Exception
{
    public new Message Message { get; } = message;
}
