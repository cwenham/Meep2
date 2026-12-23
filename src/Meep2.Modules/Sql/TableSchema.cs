using Microsoft.Data.Sqlite;

namespace Meep2.Modules;

/// <summary>A column of a table as SQLite has it.</summary>
/// <param name="Name">Its name.</param>
/// <param name="Declared">The type it was declared with, empty for none.</param>
/// <param name="KeyPosition">Its place in the table's primary key, counting from 1, or 0 if it isn't in it.</param>
internal sealed record SqlColumn(string Name, string Declared, int KeyPosition);

/// <summary>A table as it is in the database: its columns and its key, read with SQLite's <c>table_info</c>.</summary>
internal sealed class TableSchema
{
    private readonly Dictionary<string, SqlColumn> _byName;

    private TableSchema(string name, IReadOnlyList<SqlColumn> columns)
    {
        Name = name;
        Columns = columns;
        _byName = new Dictionary<string, SqlColumn>(StringComparer.OrdinalIgnoreCase);
        foreach (var column in columns)
            _byName.TryAdd(column.Name, column);
        Key = [.. columns.Where(c => c.KeyPosition > 0).OrderBy(c => c.KeyPosition)];
    }

    /// <summary>The table's name, as the pipeline gave it.</summary>
    public string Name { get; }

    /// <summary>Its columns, in order.</summary>
    public IReadOnlyList<SqlColumn> Columns { get; }

    /// <summary>The columns of its primary key, in order; none for a table keyed only by SQLite's row number.</summary>
    public IReadOnlyList<SqlColumn> Key { get; }

    /// <summary>The column of a name, ignoring case as SQLite does; or null.</summary>
    public SqlColumn? Find(string name) => _byName.GetValueOrDefault(name);

    /// <summary>The table called <paramref name="table"/>, or null if there's none.</summary>
    /// <exception cref="SqliteException">SQLite couldn't read it.</exception>
    public static TableSchema? Read(SqliteConnection connection, string table, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT name, type, pk FROM pragma_table_info(@table)";
        command.Parameters.AddWithValue("@table", table);
        var columns = new List<SqlColumn>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
                columns.Add(new SqlColumn(reader.GetString(0), reader.IsDBNull(1) ? "" : reader.GetString(1), reader.GetInt32(2)));
        }
        return columns.Count == 0 ? null : new TableSchema(table, columns);
    }

    /// <summary>The key's columns, in words, for errors: <c>OrderId</c>, or <c>Region and Number</c>.</summary>
    public string KeyText() => Key.Count switch
    {
        0 => "no key",
        1 => Key[0].Name,
        _ => string.Join(", ", Key.Take(Key.Count - 1).Select(k => k.Name)) + " and " + Key[^1].Name,
    };
}
