namespace Meep2.SDK.Tables;

// How a message type is stored as a row of a table, by Insert, Update and Delete (sql.md). Without any of these, a
// message is stored in a table named after its type, a column for each of its data properties, keyed by its Id.

/// <summary>
/// Names the table a message type is stored in, as in <c>[Table("Orders")]</c>, when <c>Insert</c>, <c>Update</c> or
/// <c>Delete</c> isn't given one. Without it, the table is named after the type, as in <c>Tick</c>.
/// </summary>
/// <param name="name">The table's name. SQLite matches names without regard to case.</param>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class TableAttribute(string name) : Attribute
{
    /// <summary>The table's name.</summary>
    public string Name { get; } = !string.IsNullOrWhiteSpace(name) ? name : throw new ArgumentException("A table needs a name.", nameof(name));
}

/// <summary>
/// Names the column a property is stored in, as in <c>[Column("order_id")]</c>. Without it, the column has the
/// property's name. Insert, Update and Delete match a message to a table's columns by these names.
/// </summary>
/// <param name="name">The column's name. SQLite matches names without regard to case.</param>
[AttributeUsage(AttributeTargets.Property, Inherited = true)]
public sealed class ColumnAttribute(string name) : Attribute
{
    /// <summary>The column's name.</summary>
    public string Name { get; } = !string.IsNullOrWhiteSpace(name) ? name : throw new ArgumentException("A column needs a name.", nameof(name));
}

/// <summary>
/// Makes a property part of its table's key, in place of the message's <c>Id</c>: a natural key, such as an order's
/// number. Mark several for a key of several columns, with <see cref="Order"/> saying their order. Update and Delete
/// find a message's row by its key, and Insert's <c>existing=</c> says what to do when a row already has it.
/// </summary>
[AttributeUsage(AttributeTargets.Property, Inherited = true)]
public sealed class KeyAttribute : Attribute
{
    /// <summary>Where the column comes in a key of several columns, lowest first; ties go in the order the properties are declared.</summary>
    public int Order { get; init; }
}

/// <summary>
/// Asks for an index on a property's column when Meep makes the table, for a column that's often looked up, such as
/// a customer's name. A table Meep didn't make is the author's to index.
/// </summary>
[AttributeUsage(AttributeTargets.Property, Inherited = true)]
public sealed class IndexedAttribute : Attribute
{
    /// <summary>Whether no two rows may have the same value in the column.</summary>
    public bool Unique { get; init; }
}

/// <summary>
/// Leaves a property out of its table: Insert doesn't store it, Update doesn't change it, and a table Meep makes has
/// no column for it. For what's worked out from other properties, or isn't worth keeping, such as a body of bytes
/// that was only needed to read the rest.
/// </summary>
[AttributeUsage(AttributeTargets.Property, Inherited = true)]
public sealed class NotStoredAttribute : Attribute;

/// <summary>
/// A table's name as a verb's parameter takes it, the same for every message: a bare name, as in
/// <c>Insert into Orders</c>, or text for a name a bare word can't be, as in <c>into "Order Lines"</c>.
/// </summary>
/// <param name="Name">The name.</param>
public sealed record TableName(string Name) : IParsable<TableName>
{
    /// <summary>The name.</summary>
    public string Name { get; } = !string.IsNullOrWhiteSpace(Name) ? Name : throw new ArgumentException("A table needs a name.", nameof(Name));

    /// <summary>Reads one from its text.</summary>
    /// <exception cref="ArgumentException">The text is empty.</exception>
    public static TableName Parse(string s, IFormatProvider? provider) => new(s);

    /// <summary>Reads one from its text, if it isn't empty.</summary>
    public static bool TryParse(string? s, IFormatProvider? provider, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out TableName result)
    {
        result = string.IsNullOrWhiteSpace(s) ? null : new TableName(s);
        return result is not null;
    }

    /// <inheritdoc/>
    public override string ToString() => Name;
}

/// <summary>
/// Says how a plugin's own kind of value is stored in a column, as in <c>[StoredBy(typeof(PlaceColumn))]</c> on a
/// <c>Place</c>, in place of JSON (sql.md, Q782). The <see cref="ColumnType"/> it names declares the column, stores the
/// value and reads it back from a column declared as it says; it needs a parameterless constructor. Give one for each
/// engine whose column types differ, each saying which maps it suits (<see cref="ColumnType.Suits"/>). A mapping added
/// to a map with <see cref="ColumnTypes.With"/> comes first, since whoever made the map chose it.
/// </summary>
/// <param name="columnType">The <see cref="ColumnType"/> that stores it.</param>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = true, Inherited = true)]
public sealed class StoredByAttribute(Type columnType) : Attribute
{
    /// <summary>The <see cref="ColumnType"/> that stores it.</summary>
    public Type ColumnType { get; } = columnType is not null && typeof(ColumnType).IsAssignableFrom(columnType) && !columnType.IsAbstract
        ? columnType
        : throw new ArgumentException($"[StoredBy] names a ColumnType that stores the value, and {columnType?.Name ?? "nothing"} isn't one.", nameof(columnType));
}
