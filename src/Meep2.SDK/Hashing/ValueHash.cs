using System.Buffers.Binary;
using System.Collections;
using System.IO.Hashing;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Numbers;
using Meep2.SDK.Tables;

namespace Meep2.SDK.Hashing;

/// <summary>
/// Works out <see cref="StableHash.OfValue"/>: feeds a value to XXH3 piece by piece, each piece marked with its kind and
/// length, so different values can't run together into the same bytes.
/// </summary>
internal sealed class ValueHash
{
    // Deeper than any message should nest; what's below it isn't compared.
    private const int MaxDepth = 32;

    // Weak, so a plugin's types don't keep the plugin loaded.
    private static readonly ConditionalWeakTable<Type, PropertyInfo[]> s_members = new();

    private readonly XxHash3 _hash = new();

    private ValueHash()
    {
    }

    /// <summary>The hash of a value, by what it holds.</summary>
    public static ulong Of(object? value)
    {
        var hash = new ValueHash();
        hash.Add(value, 0);
        return hash._hash.GetCurrentHashAsUInt64();
    }

    private void Add(object? value, int depth)
    {
        if (depth > MaxDepth)
            return;
        switch (value)
        {
            case null:
                Mark('0', 0);
                break;
            case byte[] bytes:
                Bytes(bytes);
                break;
            case ReadOnlyMemory<byte> bytes:
                Bytes(bytes.Span);
                break;
            case Memory<byte> bytes:
                Bytes(bytes.Span);
                break;
            case ArraySegment<byte> bytes:
                Bytes(bytes);
                break;
            case JsonElement json:
                Json(json, depth);
                break;
            case Message message:
                OfMessage(message, depth);
                break;
            case string or DateTime or DateTimeOffset or BigDecimal or IConvertible or IFormattable or Uri or Type or ModuleInfo or Exception:
                Text(StableHash.KeyText(value)); // as a key: 1 and "1" are the same
                break;
            case IDictionary map:
                Fields(map.Keys.Cast<object>().Select(key => (StableHash.KeyText(key), map[key])), depth);
                break;
            case IReadOnlyDictionary<string, object?> map:
                Fields(map.Select(pair => (pair.Key, pair.Value)), depth);
                break;
            case IEnumerable items:
                List(items, depth);
                break;
            default:
                Fields(MembersOf(value.GetType()).Select(member => (member.Name, member.GetValue(value))), depth);
                break;
        }
    }

    // A message by its type and its own data, not by what every message has: two with the same content have different
    // IDs and times.
    private void OfMessage(Message message, int depth)
    {
        Mark('m', 0);
        Text(message.GetType().Name);
        Fields(MembersOf(message.GetType()).Select(member => (member.Name, member.GetValue(message))), depth);
        if (message is IHasDynamicMembers members)
        {
            Fields(members.MemberNames
                .Distinct(StringComparer.Ordinal)
                .Select(name => (name, members.TryGetMember(name, out var value) ? value : null)), depth);
        }
    }

    private void Json(JsonElement json, int depth)
    {
        switch (json.ValueKind)
        {
            case JsonValueKind.Object:
                Fields(json.EnumerateObject().Select(member => (member.Name, (object?)member.Value)), depth);
                break;
            case JsonValueKind.Array:
                List(json.EnumerateArray(), depth);
                break;
            case JsonValueKind.String:
                Text(json.GetString() ?? "");
                break;
            case JsonValueKind.Number:
                // 1.50 and 1.5 are the same, as they are for a key.
                Text(BigDecimal.TryParse(json.GetRawText(), null, out var number) ? StableHash.KeyText(number) : json.GetRawText());
                break;
            case JsonValueKind.True:
                Text(StableHash.KeyText(true));
                break;
            case JsonValueKind.False:
                Text(StableHash.KeyText(false));
                break;
            default:
                Mark('0', 0);
                break;
        }
    }

    // Named values in order of their names, as the order JSON's members come in means nothing.
    private void Fields(IEnumerable<(string Name, object? Value)> fields, int depth)
    {
        var sorted = fields.OrderBy(field => field.Name, StringComparer.Ordinal).ToList();
        Mark('f', sorted.Count);
        foreach (var (name, value) in sorted)
        {
            Text(name);
            Add(value, depth + 1);
        }
    }

    private void List(IEnumerable items, int depth)
    {
        Mark('l', 0);
        foreach (var item in items)
            Add(item, depth + 1);
        Mark('e', 0);
    }

    private void Text(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        Mark('t', bytes.Length);
        _hash.Append(bytes);
    }

    private void Bytes(ReadOnlySpan<byte> bytes)
    {
        Mark('b', bytes.Length);
        _hash.Append(bytes);
    }

    private void Mark(char kind, int length)
    {
        Span<byte> mark = stackalloc byte[5];
        mark[0] = (byte)kind;
        BinaryPrimitives.WriteInt32LittleEndian(mark[1..], length);
        _hash.Append(mark);
    }

    // A type's data: what it was made with or given, and the messages it holds, as a batch's items; not what's worked
    // out from those, what every message has, or what only means something while the pipeline runs.
    private static PropertyInfo[] MembersOf(Type type) => s_members.GetValue(type, static type =>
    {
        var parameters = type.GetConstructors(BindingFlags.Public | BindingFlags.Instance)
            .SelectMany(constructor => constructor.GetParameters())
            .Select(parameter => parameter.Name)
            .OfType<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return [.. type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(property => property.DeclaringType != typeof(Message)
                && property.GetIndexParameters().Length == 0
                && property.GetMethod is { IsPublic: true }
                && !property.IsDefined(typeof(NotStoredAttribute), inherit: true)
                && !IsLive(property.PropertyType)
                && (property.SetMethod is not null || parameters.Contains(property.Name) || HoldsMessages(property.PropertyType)))];
    });

    private static bool HoldsMessages(Type type) =>
        typeof(Message).IsAssignableFrom(type) || typeof(IEnumerable<Message>).IsAssignableFrom(type);

    private static bool IsLive(Type type) =>
        typeof(Lease).IsAssignableFrom(type) || typeof(Stream).IsAssignableFrom(type) || typeof(Task).IsAssignableFrom(type)
        || typeof(Delegate).IsAssignableFrom(type) || type == typeof(Family)
        || (!type.IsValueType && type != typeof(object) && (typeof(IDisposable).IsAssignableFrom(type) || typeof(IAsyncDisposable).IsAssignableFrom(type)));
}
