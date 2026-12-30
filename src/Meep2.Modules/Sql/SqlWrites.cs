using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;
using Meep2.SDK.Tables;
using Microsoft.Data.Sqlite;

namespace Meep2.Modules;

/// <summary>A value a message gives a column.</summary>
/// <param name="Column">The column's name.</param>
/// <param name="Value">The value, as SQLite stores it.</param>
/// <param name="IsImplicit">Whether it's the <c>Id</c> or <c>Created</c> every message has, which a table needn't have a column for.</param>
internal sealed record ColumnValue(string Column, StoredValue Value, bool IsImplicit);

/// <summary>The values a message gives a row, and the columns a table made for them has (sql.md, Q766, Q774).</summary>
/// <param name="Values">The values, in order.</param>
/// <param name="Columns">The columns a table Meep makes for them has.</param>
internal sealed record RowValues(IReadOnlyList<ColumnValue> Values, IReadOnlyList<NewColumn> Columns)
{
    /// <summary>The message's own values, by the convention: its data properties, or its members (Q766).</summary>
    /// <exception cref="RowException">A value can't be stored, or a message whose members are only known on arrival has none.</exception>
    public static RowValues Own(Message message)
    {
        var own = MessageValues.Of(message);
        if (TableLayout.Of(message.GetType()).IsDynamic && own.All(v => v.IsImplicit))
            throw new RowException($"{TableWriter.Describe(message)} has no members to store. Name the columns with column=value.");
        var values = new List<ColumnValue>();
        var columns = new List<NewColumn>();
        foreach (var value in own)
        {
            var stored = Stored(value.Column, value.Value);
            values.Add(new ColumnValue(value.Column, stored, value.IsImplicit));
            columns.Add(new NewColumn(value.Column, value.Type is { } type ? SqliteColumnTypes.Default.Declare(type) : SqliteColumnTypes.Default.Declare(stored.Kind))
            {
                IsKey = value.IsKey,
                IsIndexed = value.IsIndexed,
                IsUnique = value.IsUnique,
            });
        }
        return new RowValues(values, columns);
    }

    /// <summary>
    /// The values <c>column=value</c>s name, worked out for the message, and the message's <c>Id</c> unless one of them
    /// is <c>Id</c>. A table made for them is keyed by <c>Id</c>, the message's or the one named, as in
    /// <c>Id=msg.Isbn</c> (Q774).
    /// </summary>
    /// <exception cref="EvaluationException">A value couldn't be worked out for the message.</exception>
    /// <exception cref="RowException">A value can't be stored.</exception>
    public static RowValues Named(NamedValues named, Message message)
    {
        var values = new List<ColumnValue>();
        var columns = new List<NewColumn>();
        if (!named.Any(IsId))
        {
            values.Add(new ColumnValue("Id", SqliteColumnTypes.Default.Store(message.Id), IsImplicit: true));
            columns.Add(new NewColumn("Id", SqliteColumnTypes.Default.Declare(typeof(Guid))) { IsKey = true });
        }
        foreach (var value in named)
        {
            var stored = Stored(value.Name, value.Value.Evaluate(message));
            values.Add(new ColumnValue(value.Name, stored, IsImplicit: false));
            columns.Add(new NewColumn(value.Name, SqliteColumnTypes.Default.Declare(stored.Kind)) { IsKey = IsId(value) });
        }
        return new RowValues(values, columns);
    }

    private static bool IsId(NamedValue value) => string.Equals(value.Name, "Id", StringComparison.OrdinalIgnoreCase);

    private static StoredValue Stored(string column, object? value)
    {
        try
        {
            return SqliteColumnTypes.Default.Store(value);
        }
        catch (InvalidOperationException exception)
        {
            throw new RowException($"{column} can't be stored: {exception.Message}. Mark it [NotStored], or name the columns with column=value.");
        }
    }
}

/// <summary>How Insert, Update and Delete run what they do for a message, and report what goes wrong.</summary>
internal static class SqlWrites
{
    /// <summary>
    /// Does <paramref name="write"/> for the message, or for each of a <see cref="Batched"/> message's messages in one
    /// transaction, all or none (Q772), and emits an error saying what went wrong, if anything did.
    /// </summary>
    public static void Run(TableWriter writer, Message message, ModuleContext context, Action<SqliteConnection, Message, SqliteTransaction?> write)
    {
        var items = message is Batched batch ? batch.Items : [message];
        var at = 0;
        try
        {
            var connection = writer.Connection(message, context);
            using var transaction = items.Count > 1 ? connection.BeginTransaction() : null;
            for (; at < items.Count; at++)
                write(connection, items[at], transaction);
            transaction?.Commit();
        }
        catch (Exception exception) when (exception is RowException or EvaluationException or SqliteException or IOException or UnauthorizedAccessException)
        {
            var reason = exception switch
            {
                SqliteException sqlite => writer.Refused ?? TableWriter.Reason(sqlite),
                _ => exception.Message,
            };
            if (exception is SqliteException)
                writer.Forget();
            var prefix = items.Count > 1 && at < items.Count
                ? $"{writer.Verb} wrote none of the batch's {items.Count} messages, as message {at + 1} ({TableWriter.Describe(items[at])}) failed: "
                : $"{writer.Verb} failed for {TableWriter.Describe(items[Math.Min(at, items.Count - 1)])}: ";
            context.EmitError(prefix + reason, exception, SafeText.Of(exception));
        }
    }

    /// <summary>The message a batch's table is worked out from: its first, or the message itself.</summary>
    public static Message First(Message message) => message is Batched { Count: > 0 } batch ? batch.Items[0] : message;

    /// <summary>What a dry run says of a write: the table, in the database, and whether the message may write it (Q445, Q446).</summary>
    public static DryAction Dry(TableWriter writer, string table, Message message, bool writtenInFull, Sensitivity stored, ModuleContext context)
    {
        SqlDatabase database;
        try
        {
            database = writer.Database(context);
        }
        catch (InvalidOperationException exception)
        {
            return new DryAction(table) { Refused = exception.Message };
        }
        return DryAction.Demanding($"{table} in {database.Describe()}", () => database.DemandWrite(message, writtenInFull, stored, context));
    }

    /// <summary>Names in a sentence: <c>a</c>, <c>a and b</c>, or <c>a, b and c</c>.</summary>
    public static string Join(IReadOnlyList<string> names) =>
        names.Count <= 1 ? string.Concat(names) : string.Join(", ", names.Take(names.Count - 1)) + " and " + names[^1];

    /// <summary>
    /// The SET part of an UPDATE: each value with a column in the table, checked against it, but not the <c>Id</c> and
    /// <c>Created</c> every message has, and not the table's key when <paramref name="keyFindsRow"/>, as it does without
    /// a <c>where</c>: then the key finds the row rather than changing.
    /// </summary>
    /// <exception cref="RowException">A value doesn't fit its column, or a named column isn't in the table.</exception>
    public static List<KeyValuePair<string, StoredValue>> Changes(RowValues values, TableSchema schema, bool named, bool keyFindsRow)
    {
        var changes = new List<KeyValuePair<string, StoredValue>>();
        var missing = new List<string>();
        foreach (var value in values.Values)
        {
            if (value.IsImplicit)
                continue;
            if (schema.Find(value.Column) is not { } column)
            {
                if (named)
                    missing.Add(value.Column);
                continue;
            }
            if (column.KeyPosition > 0 && (keyFindsRow || !named))
                continue;
            if (SqliteColumnTypes.Default.WhyNot(value.Value, column.Declared) is { } why)
                throw new RowException($"{value.Column} {why}.");
            changes.Add(new(column.Name, value.Value));
        }
        if (missing.Count > 0)
            throw new RowException($"{schema.Name} has no column called {Join(missing)}.");
        return changes;
    }

    /// <summary>
    /// The table's schema, or an error saying there's none: Update and Delete don't make tables, since there'd be
    /// nothing in them to change (Q773).
    /// </summary>
    public static TableSchema Existing(TableWriter writer, SqliteConnection connection, string table, SqliteTransaction? transaction, ModuleContext context) =>
        writer.Schema(connection, table, transaction)
        ?? throw new RowException($"there's no table called {table} in {writer.Database(context).Describe()}.");

    /// <summary>
    /// How sensitive what <paramref name="columns"/> stores of a message is: the message's level, unless the pipeline wrote
    /// every value, so the row says nothing of it but its <c>Id</c> (sensitivity.md, Q849).
    /// </summary>
    public static Sensitivity Stored(NamedValues columns, Message message) => Stores(columns) ? message.Sensitivity : Sensitivity.Benign;

    /// <summary>Whether <paramref name="columns"/>, or a message's own values if there are none, store something worked out from the message.</summary>
    public static bool Stores(NamedValues columns) => columns.Count == 0 || columns.Any(column => column.Value.ReadsMessage);

    /// <summary>Refuses a message that may not write the module's database, or that's too sensitive for what's stored of it to be kept.</summary>
    /// <exception cref="PermissionDeniedException">It may not.</exception>
    /// <exception cref="NotClearedException">It's too sensitive.</exception>
    /// <returns>False, having emitted why, if there's no database to write.</returns>
    public static bool Demand(TableWriter writer, Message message, bool writtenInFull, Sensitivity stored, ModuleContext context)
    {
        SqlDatabase database;
        try
        {
            database = writer.Database(context);
        }
        catch (InvalidOperationException exception)
        {
            context.EmitError(exception.Message, exception);
            return false;
        }
        database.DemandWrite(message, writtenInFull, stored, context);
        return true;
    }
}
