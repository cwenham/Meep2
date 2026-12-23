using System.Reflection;
using System.Runtime.CompilerServices;
using Meep2.SDK.Messages;

namespace Meep2.SDK.Tables;

/// <summary>
/// How messages of one type are stored as rows of a table, by the convention Insert, Update and Delete follow when a
/// pipeline doesn't say otherwise (sql.md): the table's name, a column for each of the type's data properties, and its
/// key. Worked out once for each type, from the attributes in this namespace.
/// </summary>
/// <remarks>
/// <para>
/// The table is the one <see cref="TableAttribute"/> names, or the type's name without any generic arity, such as
/// <c>Tick</c>. The columns are the type's own public data properties, as the codec records them: its constructor's
/// parameters and the properties with a setter, not those worked out from others, not live things such as streams,
/// leases and tasks, and not messages held inside it, such as a batch's items (Q766). <see cref="NotStoredAttribute"/>
/// leaves one out, and <see cref="ColumnAttribute"/> renames one. Every message's <c>Id</c> and <c>Created</c> are
/// stored too: <c>Id</c> first, as the key, unless properties are marked <see cref="KeyAttribute"/>, and then just before
/// <c>Created</c>, which is last, since a message's <c>Id</c> traces it and the history of the rows it wrote (Q766).
/// </para>
/// <para>
/// A message whose members are only known when it arrives (<see cref="IHasDynamicMembers"/>), such as JSON or a CSV
/// row, is stored by those members instead of its properties: its layout has only <c>Id</c> and <c>Created</c>, and
/// each message's members go between them (<see cref="IsDynamic"/>).
/// </para>
/// </remarks>
public sealed class TableLayout
{
    private static readonly ConditionalWeakTable<Type, TableLayout> s_layouts = new();

    private TableLayout(Type type)
    {
        Type = type;
        Table = type.GetCustomAttribute<TableAttribute>(inherit: false)?.Name ?? NameOf(type);
        IsDynamic = typeof(IHasDynamicMembers).IsAssignableFrom(type);

        var own = IsDynamic ? [] : OwnMembers(type);
        // OrderBy keeps the order declared for keys with the same Order.
        var keys = own.Where(m => m.IsKey).OrderBy(k => k.KeyOrder).ToList();
        var id = new StoredMember("Id", "Id", typeof(Guid), message => message.Id) { IsKey = keys.Count == 0, IsImplicit = true };
        var created = new StoredMember("Created", "Created", typeof(DateTime), message => message.Created) { IsImplicit = true };
        var columns = new List<StoredMember>();
        columns.AddRange(keys.Count == 0 ? [id] : keys);
        columns.AddRange(own.Where(m => !m.IsKey));
        if (keys.Count > 0)
            columns.Add(id);
        columns.Add(created);
        Columns = columns;
        Key = keys.Count == 0 ? [id] : keys;
        CheckNames(type, columns);
    }

    /// <summary>The message type.</summary>
    public Type Type { get; }

    /// <summary>The table's name.</summary>
    public string Table { get; }

    /// <summary>
    /// Whether the type's members are only known when each message arrives, so each message's own members are stored
    /// between <c>Id</c> and <c>Created</c>, rather than its properties.
    /// </summary>
    public bool IsDynamic { get; }

    /// <summary>
    /// The columns, in the order a table Meep makes has them: the key's first, then the rest, then <c>Id</c> if it isn't
    /// the key, then <c>Created</c>.
    /// </summary>
    public IReadOnlyList<StoredMember> Columns { get; }

    /// <summary>The key's columns, in order: the properties marked <see cref="KeyAttribute"/>, or the message's <c>Id</c>.</summary>
    public IReadOnlyList<StoredMember> Key { get; }

    /// <summary>Whether the key is the message's <c>Id</c>, as it is unless properties are marked <see cref="KeyAttribute"/>.</summary>
    public bool KeyIsId => Key is [{ IsImplicit: true }];

    /// <summary>The layout of <paramref name="messageType"/>.</summary>
    /// <exception cref="ArgumentException">The type isn't a message, or two of its columns have the same name.</exception>
    public static TableLayout Of(Type messageType)
    {
        ArgumentNullException.ThrowIfNull(messageType);
        if (!typeof(Message).IsAssignableFrom(messageType))
            throw new ArgumentException($"{messageType.Name} isn't a message type.", nameof(messageType));
        return s_layouts.GetValue(messageType, static type => new TableLayout(type));
    }

    /// <summary>The column a name is stored in, by the column's name or the property's, ignoring case; or null.</summary>
    public StoredMember? Find(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return Columns.FirstOrDefault(c => string.Equals(c.Column, name, StringComparison.OrdinalIgnoreCase))
            ?? Columns.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>A type's name as a table's: without a generic type's arity, as <c>Book</c> for <c>Book`1</c>.</summary>
    public static string NameOf(Type type)
    {
        ArgumentNullException.ThrowIfNull(type);
        var name = type.Name;
        var tick = name.IndexOf('`', StringComparison.Ordinal);
        return tick < 0 ? name : name[..tick];
    }

    // The type's own data properties, from its first base below Message to itself, each type's in the order declared.
    private static List<StoredMember> OwnMembers(Type type)
    {
        var chain = new List<Type>();
        for (var current = type; current is not null && current != typeof(Message); current = current.BaseType)
            chain.Insert(0, current);
        var parameters = type.GetConstructors(BindingFlags.Public | BindingFlags.Instance)
            .SelectMany(c => c.GetParameters())
            .Select(p => p.Name)
            .OfType<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var members = new List<StoredMember>();
        foreach (var declaring in chain)
        {
            foreach (var property in declaring.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).OrderBy(p => p.MetadataToken))
            {
                if (!IsData(property, parameters))
                    continue;
                var key = property.GetCustomAttribute<KeyAttribute>();
                var indexed = property.GetCustomAttribute<IndexedAttribute>();
                members.Add(new StoredMember(
                    property.GetCustomAttribute<ColumnAttribute>()?.Name ?? property.Name,
                    property.Name,
                    property.PropertyType,
                    property.GetValue)
                {
                    IsKey = key is not null,
                    KeyOrder = key?.Order ?? 0,
                    IsIndexed = indexed is not null,
                    IsUnique = indexed?.Unique ?? false,
                });
            }
        }
        return members;
    }

    private static bool IsData(PropertyInfo property, HashSet<string> parameters)
    {
        if (property.GetIndexParameters().Length > 0 || property.GetMethod is not { IsPublic: true })
            return false;
        if (property.IsDefined(typeof(NotStoredAttribute), inherit: true) || property.Name == "EqualityContract")
            return false;
        if (property.SetMethod is null && !parameters.Contains(property.Name))
            return false; // worked out from others
        return !HoldsMessagesOrLiveThings(property.PropertyType);
    }

    // Messages inside a message aren't stored, and nor are things that only mean something while the pipeline runs.
    private static bool HoldsMessagesOrLiveThings(Type type)
    {
        if (typeof(Message).IsAssignableFrom(type) || typeof(Lease).IsAssignableFrom(type) || typeof(Family) == type || typeof(Parents) == type)
            return true;
        if (typeof(Stream).IsAssignableFrom(type) || typeof(Task).IsAssignableFrom(type) || typeof(Delegate).IsAssignableFrom(type))
            return true;
        if (!type.IsValueType && type != typeof(object) && type != typeof(string)
            && (typeof(IDisposable).IsAssignableFrom(type) || typeof(IAsyncDisposable).IsAssignableFrom(type)))
            return true;
        if (type.IsArray)
            return HoldsMessagesOrLiveThings(type.GetElementType()!);
        return type.IsGenericType && type.GetGenericArguments().Any(HoldsMessagesOrLiveThings);
    }

    private static void CheckNames(Type type, List<StoredMember> columns)
    {
        var seen = new Dictionary<string, StoredMember>(StringComparer.OrdinalIgnoreCase);
        foreach (var column in columns)
        {
            if (seen.TryGetValue(column.Column, out var other))
                throw new ArgumentException($"{type.Name}'s {other.Name} and {column.Name} would both be stored in a column called {column.Column}; give one another name with [Column].", nameof(type));
            seen[column.Column] = column;
        }
    }
}

/// <summary>A member of a message stored in a column of its table (<see cref="TableLayout"/>).</summary>
public sealed class StoredMember
{
    private readonly Func<Message, object?> _read;

    internal StoredMember(string column, string name, Type type, Func<Message, object?> read)
    {
        Column = column;
        Name = name;
        Type = type;
        _read = read;
    }

    /// <summary>The column's name.</summary>
    public string Column { get; }

    /// <summary>The property's name, as expressions read it.</summary>
    public string Name { get; }

    /// <summary>The property's type.</summary>
    public Type Type { get; }

    /// <summary>Whether it's part of the table's key.</summary>
    public bool IsKey { get; init; }

    /// <summary>Its place in a key of several columns, lowest first, from <see cref="KeyAttribute.Order"/>.</summary>
    public int KeyOrder { get; init; }

    /// <summary>Whether a table Meep makes has an index on it (<see cref="IndexedAttribute"/>).</summary>
    public bool IsIndexed { get; init; }

    /// <summary>Whether that index is unique.</summary>
    public bool IsUnique { get; init; }

    /// <summary>Whether it's a member every message has, <c>Id</c> or <c>Created</c>, rather than one of the type's own.</summary>
    public bool IsImplicit { get; init; }

    /// <summary>Its value on <paramref name="message"/>, which must be of the layout's type.</summary>
    public object? ValueOf(Message message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return _read(message);
    }

    /// <inheritdoc/>
    public override string ToString() => Column == Name ? Column : $"{Name} (column {Column})";
}
