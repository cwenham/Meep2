using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Meep2.SDK.Messages;
using Meep2.SDK.Numbers;

namespace Meep2.SDK.Tables;

/// <summary>What kind of value goes into a column, for choosing a column's type and checking a value against one (sql.md, Q767).</summary>
public enum StoredKind
{
    /// <summary>Null, which goes in any column.</summary>
    Null,

    /// <summary>True or false.</summary>
    Boolean,

    /// <summary>A whole number.</summary>
    Integer,

    /// <summary>A floating-point number.</summary>
    Real,

    /// <summary>A decimal number.</summary>
    Decimal,

    /// <summary>Text.</summary>
    Text,

    /// <summary>A time, a date, a time of day or a length of time, written as text.</summary>
    Time,

    /// <summary>A UUID.</summary>
    Uuid,

    /// <summary>Bytes.</summary>
    Blob,

    /// <summary>JSON text.</summary>
    Json,
}

/// <summary>
/// A value as a database is given it, made from a message's value: its kind, and what's handed to the database's
/// driver. Made once for each value, so the check against a column and the parameter agree.
/// </summary>
/// <param name="Kind">What kind of value it is.</param>
/// <param name="Stored">What the driver is given, such as <see cref="DBNull"/>, a long, a double, a decimal, text or bytes.</param>
/// <param name="IsWhole">For a number, whether it's a whole one, which an integer column takes.</param>
public sealed record StoredValue(StoredKind Kind, object Stored, bool IsWhole)
{
    /// <summary>
    /// The mapping that stored it, if one did (<see cref="ColumnTypes.With"/> or <see cref="StoredByAttribute"/>): a
    /// column declared as that mapping <see cref="ColumnType.Reads"/> takes it, whatever the engine's own rules say.
    /// </summary>
    public ColumnType? By { get; init; }

    /// <summary>Null.</summary>
    public static StoredValue Null { get; } = new(StoredKind.Null, DBNull.Value, IsWhole: false);
}

/// <summary>
/// One mapping between values and a column type, which <see cref="ColumnTypes.With"/> puts ahead of a map's own: a type
/// an engine has that the map doesn't, such as PostgreSQL's <c>jsonb</c>, or a plugin's own kind of value, such as a
/// place on a map (sql.md, Q767).
/// </summary>
public abstract class ColumnType
{
    /// <summary>The type a column made for values this stores is declared with, such as <c>GEOGRAPHY</c>.</summary>
    public abstract string Declared { get; }

    /// <summary>Whether this stores values of <paramref name="type"/>.</summary>
    public abstract bool Stores(Type type);

    /// <summary>A value of a type this <see cref="Stores"/>, as the database is given it.</summary>
    /// <exception cref="InvalidOperationException">It can't be stored, saying why.</exception>
    public abstract StoredValue Store(object value);

    /// <summary>Whether a column declared with <paramref name="declared"/> is read by this: one declared as <see cref="Declared"/>, unless overridden.</summary>
    public virtual bool Reads(string declared) => string.Equals(declared, Declared, StringComparison.OrdinalIgnoreCase);

    /// <summary>A value the database gave back from a column this <see cref="Reads"/>, as a row holds it: as it's stored, unless overridden.</summary>
    public virtual object? Read(object stored) => stored;

    /// <summary>
    /// Whether this is for <paramref name="map"/>'s engine, when a <see cref="StoredByAttribute"/> names it: any, unless
    /// overridden, as <c>map is SqliteColumnTypes</c> would keep one to SQLite (Q782).
    /// </summary>
    public virtual bool Suits(ColumnTypes map) => true;
}

/// <summary>
/// How .NET values become a database's and come back (sql.md, Q767): the types a table Meep makes declares, what a
/// value is stored as, whether a value fits a column, and what a row's values are read back as. Each method can be
/// overridden, so an engine's map can derive from another's, as <see cref="SqliteColumnTypes"/> derives from this, and
/// <see cref="With"/> adds mappings ahead of a map's own.
/// </summary>
/// <remarks>
/// The rules here suit most SQL databases: <c>BOOLEAN</c>, <c>INTEGER</c>, <c>REAL</c>, <c>DECIMAL</c>, <c>TEXT</c>,
/// <c>DATETIME</c>, <c>DATE</c>, <c>TIME</c>, <c>TIMESPAN</c>, <c>UUID</c>, <c>BLOB</c> and <c>JSON</c>; times stored as
/// UTC text, which sorts in order; and anything else as JSON, without the values of secret headers (Q779). Whether a
/// value fits a column is each engine's own (<see cref="WhyNot"/>).
/// </remarks>
public abstract class ColumnTypes
{
    /// <summary>How times are written: UTC, as SQLite's own date functions write them, so they sort and compare in order.</summary>
    protected const string TimeFormat = "yyyy-MM-dd HH:mm:ss.FFFFFFF";

    private static readonly JsonSerializerOptions s_json = new() { MaxDepth = 32 };

    // What [StoredBy] on each value type names, made once (Q782), and every one met, for reading a column back by the
    // type it was declared with. Both are weak, so a plugin's types don't keep it loaded once its pipelines finish: the
    // table holds a type's mappings only while the type lives, and the list's references live only as long.
    private static readonly ConditionalWeakTable<Type, StoredByList> s_storedBy = new();
    private static ImmutableArray<WeakReference<ColumnType>> s_learned = [];

    private ImmutableArray<ColumnType> _added = [];

    /// <summary>The mappings <see cref="With"/> added, latest first, which come before the map's own.</summary>
    public IReadOnlyList<ColumnType> Added => _added;

    /// <summary>A copy of this map with <paramref name="type"/> ahead of its own mappings and any added before.</summary>
    public ColumnTypes With(ColumnType type)
    {
        ArgumentNullException.ThrowIfNull(type);
        var copy = (ColumnTypes)MemberwiseClone();
        copy._added = _added.Insert(0, type);
        return copy;
    }

    /// <summary>The type a column made for a property of <paramref name="type"/> is declared with.</summary>
    public string Declare(Type type)
    {
        ArgumentNullException.ThrowIfNull(type);
        type = Nullable.GetUnderlyingType(type) ?? type;
        foreach (var added in _added)
        {
            if (added.Stores(type))
                return added.Declared;
        }
        return StoredByFor(type) is { } storedBy ? storedBy.Declared : DeclareOwn(type);
    }

    /// <summary>A value as the database is given it.</summary>
    /// <exception cref="InvalidOperationException">It can't be stored, saying why.</exception>
    public StoredValue Store(object? value)
    {
        if (value is null or DBNull)
            return StoredValue.Null;
        var type = value.GetType();
        foreach (var added in _added)
        {
            if (added.Stores(type))
                return added.Store(value) with { By = added };
        }
        return StoredByFor(type) is { } storedBy ? storedBy.Store(value) with { By = storedBy } : StoreOwn(value);
    }

    /// <summary>
    /// A value the database gave back, as a row holds it: by the column's declared type, when an added mapping reads it,
    /// or one a <see cref="StoredByAttribute"/> named (Q782), or the map's own rules say more than the database stores.
    /// </summary>
    public object? Read(object? stored, string? declared)
    {
        if (stored is null or DBNull)
            return null;
        if (!string.IsNullOrEmpty(declared))
        {
            foreach (var added in _added)
            {
                if (added.Reads(declared))
                    return added.Read(stored);
            }
            foreach (var reference in s_learned)
            {
                if (reference.TryGetTarget(out var learned) && learned.Suits(this) && learned.Reads(declared))
                    return learned.Read(stored);
            }
        }
        return ReadOwn(stored, declared ?? "");
    }

    /// <summary>
    /// Why <paramref name="value"/> can't go into a column declared with <paramref name="declared"/>, as a clause such as
    /// "is text, and the column is INTEGER"; or null if it can. A column declared as the mapping that stored the value
    /// says (<see cref="StoredValue.By"/>) takes it; otherwise the engine's own rules decide (<see cref="WhyNotOwn"/>).
    /// </summary>
    public string? WhyNot(StoredValue value, string? declared)
    {
        ArgumentNullException.ThrowIfNull(value);
        return !string.IsNullOrEmpty(declared) && value.By?.Reads(declared) == true ? null : WhyNotOwn(value, declared);
    }

    /// <summary>
    /// Learns what <see cref="StoredByAttribute"/> says on an assembly's public types, so a column declared as one of
    /// their mappings says is read back as its value, even before such a value is stored (Q782). Meep does this as it
    /// loads a plugin; a value type it hasn't learned is learned when one is first stored.
    /// </summary>
    /// <exception cref="ArgumentException">A <see cref="StoredByAttribute"/> names a <see cref="ColumnType"/> that can't be made.</exception>
    public static void Learn(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        foreach (var type in assembly.GetExportedTypes())
            StoredBy(type);
    }

    /// <summary>The engine's own rule for <see cref="WhyNot"/>.</summary>
    protected abstract string? WhyNotOwn(StoredValue value, string? declared);

    /// <summary>The type a column made for a value of <paramref name="kind"/>, with no .NET type to go by, is declared with; empty for one that takes anything.</summary>
    public virtual string Declare(StoredKind kind) => kind switch
    {
        StoredKind.Boolean => "BOOLEAN",
        StoredKind.Integer => "INTEGER",
        StoredKind.Real => "REAL",
        StoredKind.Decimal => "DECIMAL",
        StoredKind.Text => "TEXT",
        StoredKind.Time => "DATETIME",
        StoredKind.Uuid => "UUID",
        StoredKind.Blob => "BLOB",
        StoredKind.Json => "JSON",
        _ => "",
    };

    /// <summary>A value's kind, in words, for errors: "a whole number", "text".</summary>
    public static string Describe(StoredValue value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return value.Kind switch
        {
            StoredKind.Boolean => "true or false",
            StoredKind.Integer => "a whole number",
            StoredKind.Real or StoredKind.Decimal => value.IsWhole ? "a whole number" : "a number with a fraction",
            StoredKind.Text => "text",
            StoredKind.Time => "a time",
            StoredKind.Uuid => "a UUID",
            StoredKind.Blob => "bytes",
            StoredKind.Json => "JSON",
            _ => "null",
        };
    }

    /// <summary>The map's own rule for <see cref="Declare(Type)"/>, for a type no added mapping stores.</summary>
    protected virtual string DeclareOwn(Type type)
    {
        if (type == typeof(bool))
            return "BOOLEAN";
        if (type == typeof(byte) || type == typeof(sbyte) || type == typeof(short) || type == typeof(ushort) || type == typeof(int)
            || type == typeof(uint) || type == typeof(long) || type == typeof(ulong) || type == typeof(BigInteger))
            return "INTEGER";
        if (type == typeof(double) || type == typeof(float) || type == typeof(Half))
            return "REAL";
        if (type == typeof(decimal))
            return "DECIMAL";
        if (type == typeof(string) || type == typeof(char) || type.IsEnum || type == typeof(BigDecimal) || type == typeof(Uri))
            return "TEXT";
        if (type == typeof(DateTime) || type == typeof(DateTimeOffset))
            return "DATETIME";
        if (type == typeof(DateOnly))
            return "DATE";
        if (type == typeof(TimeOnly))
            return "TIME";
        if (type == typeof(TimeSpan))
            return "TIMESPAN";
        if (type == typeof(Guid))
            return "UUID";
        if (type == typeof(byte[]) || type == typeof(ReadOnlyMemory<byte>) || type == typeof(Memory<byte>) || type == typeof(ArraySegment<byte>))
            return "BLOB";
        return "JSON";
    }

    /// <summary>The map's own rule for <see cref="Store"/>, for a value that isn't null and no added mapping stores.</summary>
    /// <exception cref="InvalidOperationException">It can't be stored, saying why.</exception>
    protected virtual StoredValue StoreOwn(object value)
    {
        ArgumentNullException.ThrowIfNull(value);
        switch (value)
        {
            case bool flag:
                return new StoredValue(StoredKind.Boolean, flag ? 1L : 0L, IsWhole: true);
            case sbyte or byte or short or ushort or int or uint or long:
                return new StoredValue(StoredKind.Integer, Convert.ToInt64(value, CultureInfo.InvariantCulture), IsWhole: true);
            case ulong large:
                return large <= long.MaxValue
                    ? new StoredValue(StoredKind.Integer, (long)large, IsWhole: true)
                    : new StoredValue(StoredKind.Decimal, (decimal)large, IsWhole: true);
            case BigInteger big:
                return big >= long.MinValue && big <= long.MaxValue
                    ? new StoredValue(StoredKind.Integer, (long)big, IsWhole: true)
                    : new StoredValue(StoredKind.Decimal, big.ToString(CultureInfo.InvariantCulture), IsWhole: true);
            case double real:
                return new StoredValue(StoredKind.Real, real, IsWhole: double.IsInteger(real));
            case float single:
                return new StoredValue(StoredKind.Real, (double)single, IsWhole: float.IsInteger(single));
            case Half half:
                return new StoredValue(StoredKind.Real, (double)half, IsWhole: Half.IsInteger(half));
            case decimal number:
                return new StoredValue(StoredKind.Decimal, number, IsWhole: decimal.IsInteger(number));
            case BigDecimal big:
                return new StoredValue(StoredKind.Decimal, big.ToString(), IsWhole: !big.ToString().Contains('.', StringComparison.Ordinal));
            case string text:
                return new StoredValue(StoredKind.Text, text, IsWhole: false);
            case char letter:
                return new StoredValue(StoredKind.Text, letter.ToString(), IsWhole: false);
            case Enum named:
                return new StoredValue(StoredKind.Text, named.ToString(), IsWhole: false);
            case Uri address:
                return new StoredValue(StoredKind.Text, address.ToString(), IsWhole: false);
            case DateTime time:
                return new StoredValue(StoredKind.Time, Utc(time).ToString(TimeFormat, CultureInfo.InvariantCulture), IsWhole: false);
            case DateTimeOffset offset:
                return new StoredValue(StoredKind.Time, offset.UtcDateTime.ToString(TimeFormat, CultureInfo.InvariantCulture), IsWhole: false);
            case DateOnly date:
                return new StoredValue(StoredKind.Time, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), IsWhole: false);
            case TimeOnly time:
                return new StoredValue(StoredKind.Time, time.ToString("HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture), IsWhole: false);
            case TimeSpan span:
                return new StoredValue(StoredKind.Time, span.ToString("c", CultureInfo.InvariantCulture), IsWhole: false);
            case Guid id:
                return new StoredValue(StoredKind.Uuid, id.ToString("D"), IsWhole: false);
            case byte[] bytes:
                return new StoredValue(StoredKind.Blob, bytes, IsWhole: false);
            case ReadOnlyMemory<byte> bytes:
                return new StoredValue(StoredKind.Blob, bytes.ToArray(), IsWhole: false);
            case Memory<byte> bytes:
                return new StoredValue(StoredKind.Blob, bytes.ToArray(), IsWhole: false);
            case ArraySegment<byte> bytes:
                return new StoredValue(StoredKind.Blob, bytes.ToArray(), IsWhole: false);
            case JsonElement json:
                return OfJson(json);
            default:
                return AsJson(value);
        }
    }

    /// <summary>
    /// The map's own rule for <see cref="Read"/>: by the column's declared type when it says more than the database
    /// stores, as <c>BOOLEAN</c>, <c>DECIMAL</c>, <c>DATETIME</c>, <c>UUID</c> and <c>JSON</c> do; otherwise as stored. A
    /// value that doesn't read as its column's type says is given as it's stored.
    /// </summary>
    protected virtual object? ReadOwn(object stored, string declared)
    {
        ArgumentNullException.ThrowIfNull(stored);
        var type = (declared ?? "").ToUpperInvariant();
        if (type.Length == 0)
            return stored;
        if (type.Contains("BOOL", StringComparison.Ordinal))
        {
            return stored switch
            {
                long whole => whole != 0,
                double real => real != 0,
                string text when bool.TryParse(text, out var flag) => flag,
                _ => stored,
            };
        }
        if (type.Contains("DEC", StringComparison.Ordinal) || type.Contains("MONEY", StringComparison.Ordinal) || type == "NUMERIC")
        {
            return stored switch
            {
                long whole => (decimal)whole,
                double real when Math.Abs(real) < 7.9e28 => (decimal)real,
                string text when decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) => number,
                _ => stored,
            };
        }
        if (stored is string written)
        {
            if (type.Contains("TIMESPAN", StringComparison.Ordinal) || type.Contains("DURATION", StringComparison.Ordinal))
                return TimeSpan.TryParse(written, CultureInfo.InvariantCulture, out var span) ? span : stored;
            if (type.Contains("DATE", StringComparison.Ordinal) || type.Contains("TIMESTAMP", StringComparison.Ordinal))
            {
                return DateTime.TryParse(written, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var time)
                    ? time
                    : stored;
            }
            if (type.Contains("TIME", StringComparison.Ordinal))
                return TimeOnly.TryParse(written, CultureInfo.InvariantCulture, out var timeOfDay) ? timeOfDay : stored;
            if (type.Contains("UUID", StringComparison.Ordinal) || type.Contains("GUID", StringComparison.Ordinal))
                return Guid.TryParse(written, out var id) ? id : stored;
            if (type.Contains("JSON", StringComparison.Ordinal))
                return ParseJson(written) ?? stored;
        }
        if (stored is byte[] { Length: 16 } bytes && (type.Contains("UUID", StringComparison.Ordinal) || type.Contains("GUID", StringComparison.Ordinal)))
            return new Guid(bytes);
        if (stored is long or double && type.Contains("JSON", StringComparison.Ordinal))
            return ParseJson(Convert.ToString(stored, CultureInfo.InvariantCulture)!) ?? stored;
        return stored;
    }

    /// <summary>
    /// A JSON value as stored: text, numbers, true and false as themselves, so JSON's <c>"name": "Bob"</c> is stored as
    /// <c>Bob</c>; objects and arrays as JSON text.
    /// </summary>
    protected virtual StoredValue OfJson(JsonElement json) => json.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => StoredValue.Null,
        JsonValueKind.String => new StoredValue(StoredKind.Text, json.GetString()!, IsWhole: false),
        JsonValueKind.True => new StoredValue(StoredKind.Boolean, 1L, IsWhole: true),
        JsonValueKind.False => new StoredValue(StoredKind.Boolean, 0L, IsWhole: true),
        JsonValueKind.Number when json.TryGetInt64(out var whole) => new StoredValue(StoredKind.Integer, whole, IsWhole: true),
        JsonValueKind.Number when json.TryGetDecimal(out var number) => new StoredValue(StoredKind.Decimal, number, IsWhole: decimal.IsInteger(number)),
        JsonValueKind.Number => new StoredValue(StoredKind.Real, json.GetDouble(), IsWhole: double.IsInteger(json.GetDouble())),
        _ => new StoredValue(StoredKind.Json, json.GetRawText(), IsWhole: false),
    };

    /// <summary>Any other value, as JSON text, without the values of secret headers (Q779).</summary>
    /// <exception cref="InvalidOperationException">It can't be written as JSON, saying why.</exception>
    protected virtual StoredValue AsJson(object value)
    {
        ArgumentNullException.ThrowIfNull(value);
        string text;
        try
        {
            var node = JsonSerializer.SerializeToNode(value, value.GetType(), s_json);
            LeaveOutSecrets(node);
            text = node?.ToJsonString() ?? "null";
        }
        catch (Exception exception) when (exception is NotSupportedException or JsonException or InvalidOperationException)
        {
            throw new InvalidOperationException($"a {value.GetType().Name} can't be stored as JSON: {exception.Message}", exception);
        }
        return new StoredValue(StoredKind.Json, text, IsWhole: false);
    }

    // Leaves out what Record leaves out of a recording: the values of Authorization, Proxy-Authorization, Cookie and
    // Set-Cookie, wherever they're keys, so a stored request's headers keep no one's token (sql.md, Q779).
    private static void LeaveOutSecrets(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject members:
                foreach (var name in members.Select(m => m.Key).ToList())
                {
                    if (SecretHeaders.Names.Contains(name))
                        members[name] = SecretHeaders.LeftOut;
                    else
                        LeaveOutSecrets(members[name]);
                }
                break;
            case JsonArray items:
                foreach (var item in items)
                    LeaveOutSecrets(item);
                break;
        }
    }

    // The mapping a [StoredBy] on the value's type names for this map's engine, if any (Q782).
    private ColumnType? StoredByFor(Type type)
    {
        foreach (var storedBy in StoredBy(type).Types)
        {
            if (storedBy.Suits(this))
                return storedBy;
        }
        return null;
    }

    private static StoredByList StoredBy(Type type)
    {
        if (s_storedBy.TryGetValue(type, out var known))
            return known;
        var made = new StoredByList(type.GetCustomAttributes<StoredByAttribute>(inherit: true).Select(a => Make(a.ColumnType, type)).ToImmutableArray());
        if (!s_storedBy.TryAdd(type, made))
            return s_storedBy.TryGetValue(type, out known) ? known : made;
        if (!made.Types.IsEmpty)
            ImmutableInterlocked.Update(ref s_learned, Learned, made.Types);
        return made;
    }

    // The mappings learned so far, with these, leaving out any whose plugin has gone.
    private static ImmutableArray<WeakReference<ColumnType>> Learned(ImmutableArray<WeakReference<ColumnType>> all, ImmutableArray<ColumnType> more) =>
        [.. all.Where(r => r.TryGetTarget(out _)), .. more.Select(t => new WeakReference<ColumnType>(t))];

    // What [StoredBy] on a type names, as a class, since a weak table holds only those.
    private sealed record StoredByList(ImmutableArray<ColumnType> Types);

    private static ColumnType Make(Type columnType, Type valueType)
    {
        try
        {
            return (ColumnType)Activator.CreateInstance(columnType, nonPublic: true)!;
        }
        catch (Exception exception) when (exception is MissingMethodException or TargetInvocationException or MemberAccessException)
        {
            throw new ArgumentException(
                $"{valueType.Name} is stored by {columnType.Name}, which can't be made: a ColumnType named by [StoredBy] needs a parameterless constructor. {exception.InnerException?.Message ?? exception.Message}",
                exception);
        }
    }

    private static DateTime Utc(DateTime time) => time.Kind switch
    {
        DateTimeKind.Local => time.ToUniversalTime(),
        _ => time, // Unspecified is taken as UTC, as SQLite takes it.
    };

    private static JsonElement? ParseJson(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
