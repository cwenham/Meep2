using System.Buffers;
using System.Collections;
using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Numbers;

namespace Meep2.Codec;

/// <summary>
/// Converts the values a segment held back into the types a message's fields declare. The type made is always the one
/// declared, never one the recording names, so a recording can't choose what's made. A value that can't be the type
/// declared, such as text where a number belongs, comes back as <see cref="NotConverted"/>.
/// </summary>
internal static class ValueConverter
{
    /// <summary>What a value that can't be converted comes back as.</summary>
    public sealed class NotConverted
    {
        public static readonly NotConverted Instance = new();

        private NotConverted()
        {
        }
    }

    /// <summary>
    /// <paramref name="value"/> as <paramref name="target"/>, or <see cref="NotConverted.Instance"/>. Messages, modules
    /// and records it refers to are found through <paramref name="builder"/>.
    /// </summary>
    public static object? Convert(object? value, Type target, MessageBuilder builder)
    {
        if (Nullable.GetUnderlyingType(target) is { } underlying)
            return value is null ? null : Convert(value, underlying, builder);
        if (value is null)
            return target.IsValueType ? NotConverted.Instance : null;
        if (target == typeof(object))
            return Plain(value, builder);
        switch (value)
        {
            case EntryRef entry:
                return builder.Entry(entry.Index) is { } message && target.IsInstanceOfType(message) ? message : NotConverted.Instance;
            case ModuleRef module:
                return target.IsAssignableFrom(typeof(ModuleInfo)) ? builder.Module(module.Index) : NotConverted.Instance;
            case ObjectValue record:
                return builder.Record(record, target);
            case JsonValue json:
                return target == typeof(JsonElement) ? ToJson(json.Value) : NotConverted.Instance;
            case RecordedException exception:
                return target.IsInstanceOfType(exception) ? exception : NotConverted.Instance;
            case CutValue cut:
                // A value cut at bodies= comes back as what was kept of it (Q430); one that wants the whole of it,
                // such as a CutValue, gets that.
                return target.IsInstanceOfType(cut) ? cut : Convert(cut.Kept, target, builder);
        }
        if (target.IsInstanceOfType(value) && value is not List<object?> && value is not MapValue)
            return value;
        if (target.IsEnum)
            return ToEnum(value, target);
        if (Scalar(value, target) is var scalar and not NotConverted)
            return scalar;
        if (value is string text)
            return Parse(text, target);
        if (value is ReadOnlyMemory<byte> bytes)
            return ToBytes(bytes, target);
        if (value is MapValue map)
            return ToDictionary(map, target, builder);
        if (value is List<object?> items)
            return ToCollection(items, target, builder);
        return NotConverted.Instance;
    }

    /// <summary>A value as plain .NET values, for a field whose type isn't known: lists, dictionaries, JSON and messages.</summary>
    public static object? Plain(object? value, MessageBuilder builder)
    {
        switch (value)
        {
            case EntryRef entry:
                return builder.Entry(entry.Index);
            case ModuleRef module:
                return builder.Module(module.Index);
            case JsonValue json:
                return ToJson(json.Value);
            case ObjectValue record:
                return builder.Record(record, typeof(object));
            case MapValue map:
                if (map.Pairs.All(p => p.Key is string))
                {
                    var named = new Dictionary<string, object?>(map.Pairs.Count, map.FoldedKeys ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
                    foreach (var (key, item) in map.Pairs)
                        named[(string)key!] = Plain(item, builder);
                    return named;
                }
                var keyed = new Dictionary<object, object?>(map.Pairs.Count);
                foreach (var (key, item) in map.Pairs)
                {
                    if (key is not null)
                        keyed[Plain(key, builder)!] = Plain(item, builder);
                }
                return keyed;
            case List<object?> items:
                var plain = new List<object?>(items.Count);
                foreach (var item in items)
                    plain.Add(Plain(item, builder));
                return plain;
            default:
                return value;
        }
    }

    /// <summary>JSON held as CBOR, as a <see cref="JsonElement"/>.</summary>
    public static JsonElement ToJson(object? value)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { SkipValidation = true, MaxDepth = CodecLimits.Default.MaxDepth + 1 }))
            WriteJson(writer, value);
        using var document = JsonDocument.Parse(buffer.WrittenMemory, new JsonDocumentOptions { MaxDepth = CodecLimits.Default.MaxDepth + 1 });
        return document.RootElement.Clone();
    }

    /// <summary>Writes a value read back as JSON, as <c>meep replay --print</c> and <see cref="ToJson"/> do.</summary>
    public static void WriteJson(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                break;
            case string text:
                writer.WriteStringValue(text);
                break;
            case bool flag:
                writer.WriteBooleanValue(flag);
                break;
            case long whole:
                writer.WriteNumberValue(whole);
                break;
            case ulong large:
                writer.WriteNumberValue(large);
                break;
            case double real when double.IsFinite(real):
                writer.WriteNumberValue(real);
                break;
            case double real:
                writer.WriteStringValue(real.ToString(CultureInfo.InvariantCulture));
                break;
            case BigInteger integer:
                writer.WriteRawValue(integer.ToString(CultureInfo.InvariantCulture), skipInputValidation: true);
                break;
            case BigDecimal number:
                writer.WriteRawValue(number.ToString(), skipInputValidation: true);
                break;
            case CutValue cut:
                WriteJson(writer, cut.Kept);
                break;
            case JsonValue json:
                WriteJson(writer, json.Value);
                break;
            case MapValue map:
                writer.WriteStartObject();
                foreach (var (key, item) in map.Pairs)
                {
                    writer.WritePropertyName(KeyText(key));
                    WriteJson(writer, item);
                }
                writer.WriteEndObject();
                break;
            case List<object?> items:
                writer.WriteStartArray();
                foreach (var item in items)
                    WriteJson(writer, item);
                writer.WriteEndArray();
                break;
            case ReadOnlyMemory<byte> bytes:
                writer.WriteBase64StringValue(bytes.Span);
                break;
            case Guid id:
                writer.WriteStringValue(id);
                break;
            case DateTime time:
                writer.WriteStringValue(time);
                break;
            case DateTimeOffset offset:
                writer.WriteStringValue(offset);
                break;
            case TimeSpan span:
                writer.WriteStringValue(span.ToString("c", CultureInfo.InvariantCulture));
                break;
            default:
                writer.WriteStringValue(System.Convert.ToString(value, CultureInfo.InvariantCulture));
                break;
        }
    }

    private static string KeyText(object? key) => key switch
    {
        null => "",
        string text => text,
        CutValue { Kept: string text } => text,
        _ => System.Convert.ToString(key, CultureInfo.InvariantCulture) ?? "",
    };

    // By name, in any case if there's none in the case it was written: what's an enumeration now may have been text of
    // another case in an earlier version, as AuditFinding.Severity was. A name this version doesn't have makes the whole
    // message unreadable, rather than quietly being the choice numbered 0, which could make something serious look
    // harmless (enums.md, Q928).
    private static object ToEnum(object value, Type target) => value switch
    {
        string name when Enum.TryParse(target, name, ignoreCase: false, out var parsed) || Enum.TryParse(target, name, ignoreCase: true, out parsed) => parsed,
        string name => throw new FormatException($"it has a {target.Name} of {name}, which this version doesn't know"),
        long number => Enum.ToObject(target, number),
        ulong number => Enum.ToObject(target, number),
        _ => NotConverted.Instance,
    };

    // Numbers, booleans, times and IDs as the type declared, checked so a number too big for it isn't converted.
    private static object? Scalar(object value, Type target)
    {
        try
        {
            return value switch
            {
                long or ulong or BigInteger => Integer(value, target),
                double real => target == typeof(float) ? (float)real
                    : target == typeof(Half) ? (Half)real
                    : target == typeof(decimal) ? (decimal)real
                    : target == typeof(BigDecimal) ? (BigDecimal)(decimal)real
                    : NotConverted.Instance,
                BigDecimal number => target == typeof(decimal) ? (decimal)number
                    : target == typeof(double) ? (double)number
                    : target == typeof(float) ? (float)(double)number
                    : NotConverted.Instance,
                string { Length: 1 } letter when target == typeof(char) => letter[0],
                _ => NotConverted.Instance,
            };
        }
        catch (OverflowException)
        {
            return NotConverted.Instance;
        }
    }

    private static object Integer(object value, Type target)
    {
        var integer = value switch
        {
            long whole => (BigInteger)whole,
            ulong large => (BigInteger)large,
            _ => (BigInteger)value,
        };
        if (target == typeof(long))
            return (long)integer;
        if (target == typeof(int))
            return (int)integer;
        if (target == typeof(short))
            return (short)integer;
        if (target == typeof(sbyte))
            return (sbyte)integer;
        if (target == typeof(ulong))
            return (ulong)integer;
        if (target == typeof(uint))
            return (uint)integer;
        if (target == typeof(ushort))
            return (ushort)integer;
        if (target == typeof(byte))
            return (byte)integer;
        if (target == typeof(BigInteger))
            return integer;
        if (target == typeof(Int128))
            return (Int128)integer;
        if (target == typeof(UInt128))
            return (UInt128)integer;
        if (target == typeof(double))
            return (double)integer;
        if (target == typeof(float))
            return (float)integer;
        if (target == typeof(decimal))
            return (decimal)integer;
        if (target == typeof(BigDecimal))
            return (BigDecimal)integer;
        return NotConverted.Instance;
    }

    // Text as a type that's written as text: a URI, a version, an address, a date, or anything else parsable.
    private static object? Parse(string text, Type target)
    {
        if (target == typeof(Uri))
            return Uri.TryCreate(text, UriKind.RelativeOrAbsolute, out var uri) ? uri : NotConverted.Instance;
        if (target == typeof(System.Net.EndPoint) || target == typeof(System.Net.IPEndPoint))
            return System.Net.IPEndPoint.TryParse(text, out var endPoint) ? endPoint : NotConverted.Instance;
        if (target == typeof(System.Net.IPAddress))
            return System.Net.IPAddress.TryParse(text, out var address) ? address : NotConverted.Instance;
        var parsable = target.GetInterfaces().FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IParsable<>));
        if (parsable is null)
            return NotConverted.Instance;
        var tryParse = target.GetMethod("TryParse", [typeof(string), typeof(IFormatProvider), target.MakeByRefType()]);
        if (tryParse is null)
            return NotConverted.Instance;
        object?[] arguments = [text, CultureInfo.InvariantCulture, null];
        return tryParse.Invoke(null, arguments) is true ? arguments[2] : NotConverted.Instance;
    }

    private static object ToBytes(ReadOnlyMemory<byte> bytes, Type target)
    {
        if (target == typeof(byte[]))
            return bytes.ToArray();
        if (target == typeof(Memory<byte>))
            return new Memory<byte>(bytes.ToArray());
        if (target == typeof(ArraySegment<byte>))
            return new ArraySegment<byte>(bytes.ToArray());
        if (target == typeof(string))
            return Encoding.UTF8.GetString(bytes.Span);
        return NotConverted.Instance;
    }

    // A list as the collection declared: an array, a list, an immutable array or list, a set, or anything made from
    // an IEnumerable<T>.
    private static object? ToCollection(List<object?> items, Type target, MessageBuilder builder)
    {
        var element = ElementType(target);
        if (element is null)
            return NotConverted.Instance;
        var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(element), items.Count)!;
        foreach (var item in items)
        {
            var converted = Convert(item, element, builder);
            if (converted is NotConverted)
                return NotConverted.Instance;
            list.Add(converted);
        }
        if (target.IsArray)
        {
            var array = Array.CreateInstance(element, list.Count);
            list.CopyTo(array, 0);
            return array;
        }
        if (target.IsAssignableFrom(list.GetType()))
            return list;
        if (target.IsGenericType && target.GetGenericTypeDefinition() == typeof(ImmutableArray<>))
            return typeof(ImmutableArray).GetMethods().First(m => m.Name == nameof(ImmutableArray.CreateRange) && m.GetParameters().Length == 1)
                .MakeGenericMethod(element).Invoke(null, [list]);
        if (target.IsGenericType && target.GetGenericTypeDefinition() is var definition
            && (definition == typeof(ImmutableList<>) || definition == typeof(IImmutableList<>)))
            return typeof(ImmutableList).GetMethods().First(m => m.Name == nameof(ImmutableList.CreateRange) && m.GetParameters().Length == 1)
                .MakeGenericMethod(element).Invoke(null, [list]);
        var set = typeof(HashSet<>).MakeGenericType(element);
        if (target.IsInterface && target.IsAssignableFrom(set))
            return Activator.CreateInstance(set, list);
        var enumerable = typeof(IEnumerable<>).MakeGenericType(element);
        if (!target.IsAbstract && target.GetConstructor([enumerable]) is { } fromItems)
            return fromItems.Invoke([list]);
        return NotConverted.Instance;
    }

    private static Type? ElementType(Type target)
    {
        if (target.IsArray)
            return target.GetElementType();
        if (target == typeof(string))
            return null;
        if (target.IsGenericType && target.GetGenericTypeDefinition() == typeof(IEnumerable<>))
            return target.GetGenericArguments()[0];
        return target.GetInterfaces()
            .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>))?
            .GetGenericArguments()[0];
    }

    // A dictionary as the dictionary declared, keeping whether its keys ignore case.
    private static object? ToDictionary(MapValue map, Type target, MessageBuilder builder)
    {
        var (keyType, valueType) = PairTypes(target);
        if (keyType is null || valueType is null)
            return NotConverted.Instance;
        var type = typeof(Dictionary<,>).MakeGenericType(keyType, valueType);
        var dictionary = (IDictionary)(map.FoldedKeys && keyType == typeof(string)
            ? Activator.CreateInstance(type, map.Pairs.Count, StringComparer.OrdinalIgnoreCase)!
            : Activator.CreateInstance(type, map.Pairs.Count)!);
        foreach (var (key, item) in map.Pairs)
        {
            var convertedKey = Convert(key, keyType, builder);
            var convertedValue = Convert(item, valueType, builder);
            if (convertedKey is null or NotConverted || convertedValue is NotConverted)
                return NotConverted.Instance;
            dictionary[convertedKey] = convertedValue;
        }
        if (target.IsAssignableFrom(type))
            return dictionary;
        var pairs = typeof(IDictionary<,>).MakeGenericType(keyType, valueType);
        if (!target.IsAbstract && target.GetConstructor([pairs]) is { } fromPairs)
            return fromPairs.Invoke([dictionary]);
        return NotConverted.Instance;
    }

    private static (Type? Key, Type? Value) PairTypes(Type target)
    {
        var candidates = target.IsInterface ? target.GetInterfaces().Append(target) : target.GetInterfaces();
        foreach (var candidate in candidates)
        {
            if (!candidate.IsGenericType)
                continue;
            var definition = candidate.GetGenericTypeDefinition();
            if (definition == typeof(IDictionary<,>) || definition == typeof(IReadOnlyDictionary<,>))
                return (candidate.GetGenericArguments()[0], candidate.GetGenericArguments()[1]);
        }
        return (null, null);
    }
}
