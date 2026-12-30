using System.Text;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Tables;
using Microsoft.Data.Sqlite;

namespace Meep2.Modules;

/// <summary>
/// What Insert, Update and Delete share (sql.md): the module's database and its connection, held from the first
/// message until the module is disposed, the tables it has looked at, and how a message's values meet a table's
/// columns. A module handles one message at a time, so none of this is shared between threads.
/// </summary>
internal sealed class TableWriter(IDatabaseParameters parameters, string verb) : IDisposable
{
    private readonly Dictionary<string, TableSchema> _tables = new(StringComparer.OrdinalIgnoreCase);
    private SqlDatabase? _database;
    private ConfinedConnection? _connection;
    private readonly MessageFiles _files = new(pathsQuoteMessages: false);

    /// <summary>The verb, for errors.</summary>
    public string Verb => verb;

    /// <summary>The module's database.</summary>
    /// <exception cref="InvalidOperationException">There's no Meep folder for the pipeline's own.</exception>
    public SqlDatabase Database(ModuleContext context) => _database ??= SqlDatabase.For(parameters, context);

    /// <summary>
    /// The module's connection, opened the first time it's needed. A database made for a <paramref name="message"/> that's
    /// compromising or above can be read only by the person running Meep, and one that's there already and that others can
    /// read gets a notice (sensitivity.md, Q848).
    /// </summary>
    /// <exception cref="SqliteException">SQLite couldn't open or make the database.</exception>
    public SqliteConnection Connection(Message message, ModuleContext context)
    {
        var database = Database(context);
        var keptPrivate = database.KeptPrivate(message, context);
        if (keptPrivate)
            _files.Check(database.Path, context);
        return _connection ??= database.OpenToWrite(keptPrivate);
    }

    /// <summary>Why the connection refused SQL that reached past its database, and what to do instead; or null if it hasn't (Q938).</summary>
    public string? Refused => _connection?.Refused;

    /// <summary>The table called <paramref name="table"/> as it is now, or null if there's none.</summary>
    public TableSchema? Schema(SqliteConnection connection, string table, SqliteTransaction? transaction)
    {
        if (_tables.TryGetValue(table, out var known))
            return known;
        var schema = TableSchema.Read(connection, table, transaction);
        if (schema is not null)
            _tables[table] = schema;
        return schema;
    }

    /// <summary>
    /// Forgets what it knew of the tables and closes the connection, after SQLite refused something, in case a table
    /// changed under it or the connection broke; the next message looks again.
    /// </summary>
    public void Forget()
    {
        _tables.Clear();
        _connection?.Dispose();
        _connection = null;
    }

    /// <summary>
    /// Makes a table for these columns, unless one has been made meanwhile, with a primary key of the columns marked
    /// as key (none for SQLite's own row number), and the indexes the columns ask for (Q774, Q776).
    /// </summary>
    public TableSchema Create(SqliteConnection connection, string table, IReadOnlyList<NewColumn> columns, SqliteTransaction? transaction)
    {
        var sql = new StringBuilder("CREATE TABLE IF NOT EXISTS ").Append(SqlText.Name(table)).Append(" (");
        sql.AppendJoin(", ", columns.Select(c => c.Declared.Length > 0 ? $"{SqlText.Name(c.Name)} {c.Declared}" : SqlText.Name(c.Name)));
        var key = columns.Where(c => c.IsKey).ToList();
        if (key.Count > 0)
            sql.Append(", PRIMARY KEY (").AppendJoin(", ", key.Select(c => SqlText.Name(c.Name))).Append(')');
        sql.Append(')');
        Execute(connection, sql.ToString(), transaction);
        foreach (var column in columns.Where(c => c.IsIndexed && !(c.IsKey && key.Count == 1)))
        {
            Execute(connection, $"CREATE {(column.IsUnique ? "UNIQUE " : "")}INDEX IF NOT EXISTS {SqlText.Name(table + "_" + column.Name)} ON {SqlText.Name(table)} ({SqlText.Name(column.Name)})", transaction);
        }
        _tables.Remove(table);
        return Schema(connection, table, transaction) ?? throw new InvalidOperationException($"SQLite made no table {table}.");
    }

    /// <summary>Runs SQL with values for its placeholders, and says how many rows it changed.</summary>
    public static int Execute(SqliteConnection connection, string sql, SqliteTransaction? transaction, IReadOnlyList<KeyValuePair<string, object>>? values = null)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        if (values is not null)
        {
            foreach (var (name, value) in values)
                command.Parameters.AddWithValue(name, value);
        }
        return command.ExecuteNonQuery();
    }

    /// <summary>
    /// The values that find a message's row by the table's key (Q771): a value for each of the key's columns, from a
    /// <c>column=value</c> of the column's name in <paramref name="named"/>, as <c>Id=msg.Isbn</c>; or from the
    /// message's member of the column's name, or the column the message's type stores it in.
    /// </summary>
    /// <exception cref="RowException">The table has no key, or the message has no value for part of it.</exception>
    public WhereClause KeyOf(Message message, TableSchema schema, string what, RowValues? named = null)
    {
        if (schema.Key.Count == 0)
            throw new RowException($"{schema.Name} has no primary key to find {what} by, so give {Verb} a where, as in where \"Name = {{msg.Name}}\".");
        var values = MessageValues.Of(message);
        var sql = new StringBuilder();
        var parameters = new List<KeyValuePair<string, object>>();
        foreach (var column in schema.Key)
        {
            var stored = named?.Values.FirstOrDefault(v => !v.IsImplicit && string.Equals(v.Column, column.Name, StringComparison.OrdinalIgnoreCase))?.Value
                ?? (values.FirstOrDefault(v => string.Equals(v.Column, column.Name, StringComparison.OrdinalIgnoreCase)) is { } value
                    ? SqliteColumnTypes.Default.Store(value.Value)
                    : throw new RowException($"{schema.Name}'s key is {schema.KeyText()}, and {Describe(message)} has no {column.Name} to find {what} by. Give {Verb} a where, as in where \"{column.Name} = {{msg.…}}\", or name it, as in {column.Name}=msg.…."));
            if (sql.Length > 0)
                sql.Append(" AND ");
            var name = "@key_" + parameters.Count;
            sql.Append(SqlText.Name(column.Name)).Append(" = ").Append(name);
            parameters.Add(new(name, stored.Stored));
        }
        return new WhereClause(sql.ToString(), parameters);
    }

    /// <summary>
    /// The values a <c>where</c> gives, worked out for a message, as a clause for a command (Q762), its holes' values
    /// passed as parameters.
    /// </summary>
    /// <exception cref="EvaluationException">A hole couldn't be worked out for the message.</exception>
    /// <exception cref="InvalidOperationException">A hole's value can't be stored, saying why.</exception>
    public static WhereClause WhereOf(TextWithValues where, Message message)
    {
        var made = SqlText.For(where, message);
        return new WhereClause("(" + made.Text + ")", [.. made.Values.Select((v, i) => new KeyValuePair<string, object>(SqlText.Placeholder(i), v))]);
    }

    /// <summary>A message's type, in words, for errors: <c>Tick</c>, or <c>the row from Orders</c>.</summary>
    public static string Describe(Message message) =>
        message is Row { SourceTable: { } table } ? $"the row from {table}" : SDK.Tables.TableLayout.NameOf(message.GetType());

    /// <summary>SQLite's reason, without the code it puts in front, as in <c>no such table: Orders</c>.</summary>
    public static string Reason(SqliteException exception)
    {
        var text = exception.Message;
        var start = text.IndexOf(": '", StringComparison.Ordinal);
        return start >= 0 && text.EndsWith("'.", StringComparison.Ordinal) ? text[(start + 3)..^2] : text;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _connection?.Dispose();
        _connection = null;
    }
}

/// <summary>A column of a table Meep makes.</summary>
/// <param name="Name">Its name.</param>
/// <param name="Declared">The type it's declared with, or empty for one that takes anything.</param>
internal sealed record NewColumn(string Name, string Declared)
{
    /// <summary>Whether it's part of the primary key.</summary>
    public bool IsKey { get; init; }

    /// <summary>Whether it's indexed, and uniquely.</summary>
    public bool IsIndexed { get; init; }

    /// <inheritdoc cref="IsIndexed"/>
    public bool IsUnique { get; init; }
}

/// <summary>A <c>WHERE</c> clause's text and the values for its placeholders.</summary>
/// <param name="Text">The condition.</param>
/// <param name="Values">The placeholders' values, by name.</param>
internal sealed record WhereClause(string Text, IReadOnlyList<KeyValuePair<string, object>> Values);

/// <summary>A message can't become, find or change a row, for a reason a pipeline's author can fix.</summary>
internal sealed class RowException(string message) : Exception(message);
