using System.Text;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;
using Meep2.SDK.Tables;
using Microsoft.Data.Sqlite;

namespace Meep2.Modules;

/// <summary>
/// Adds a row to a SQLite table for each message. A passthrough module: messages carry on downstream straight away. In
/// Meeplang: <c>Insert</c>, <c>Insert into Orders</c>, or <c>Insert into Readings sensor=msg.Name value=msg.Value</c>.
/// </summary>
/// <remarks>
/// <para>
/// Without a table, a message goes to its type's: the one its <c>[Table]</c> attribute names, or one named after the
/// type, as in <c>Tick</c>; a <see cref="Row"/> goes back to the table it was read from (sql.md, Q769). Without
/// columns, its data properties are stored in the columns of their names, and one that has no column is an error
/// (Q766, Q775). With <c>column=value</c>s, only those are stored.
/// </para>
/// <para>
/// A database or table that isn't there is made: a table with a column for each value, typed by the value (Q767), keyed
/// by the message's <c>Id</c> or the properties marked <c>[Key]</c>, and indexed as <c>[Indexed]</c> asks; or, made
/// from <c>column=value</c>s, those columns, keyed by <c>Id</c>: the message's, or the one named, as in
/// <c>Id=msg.Isbn</c> (Q774). <c>existing=</c> says what to do with a row
/// that has the message's key already: <c>error</c>, <c>ignore</c> or <c>update</c> (Q770).
/// </para>
/// <para>
/// A <see cref="Batched"/> message is stored as its messages, in one transaction: all of them, or, if one fails, none
/// (Q772). Each message must hold <c>meep.data.write</c> for a database in Meep's folder, or <c>meep.files.write</c>
/// for a file. An error is stored only by a line with <c>@errors</c>, which takes nothing else: in the table it names,
/// or the error's own, <c>Errors</c>. Elsewhere, an error is left for the error policy (Q778).
/// </para>
/// </remarks>
[Verb("Insert")]
[Role(VerbRole.Outlet)]
[ChecksPermission(MeepPermissions.DataWrite, "the database it names, or the pipeline's own")]
[ChecksPermission(MeepPermissions.FilesWrite, "the database file= names")]
public sealed class Insert(InsertParameters parameters) : APassthrough<Message>, IDryTarget, IHasExit<InsertParameters>, IDisposable
{
    /// <summary>The database, if anything stored is worked out from the message.</summary>
    public static Exit ExitWith(InsertParameters parameters, bool forErrors)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        return SqlWrites.Stores(parameters.Columns) ? SqlDatabase.ExitOf(parameters) : Exit.None;
    }

    private readonly TableWriter _writer = new(parameters, "Insert");

    /// <inheritdoc/>
    protected override ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken)
    {
        // An error is stored only by a line that takes nothing else, so a table can't be made from one by mistake (Q778).
        if (message is ErrorMessage error && !context.TakesOnlyErrors)
        {
            context.LeftAlone(error);
            return ValueTask.CompletedTask;
        }
        if (SqlWrites.Demand(_writer, message, writtenInFull: true, SqlWrites.Stored(parameters.Columns, message), context))
            SqlWrites.Run(_writer, message, context, Store);
        return ValueTask.CompletedTask;
    }

    /// <summary>The table it would have stored in, in the database it names, checked as it would be (Q445, Q446).</summary>
    public DryAction Dry(Message message, ModuleContext context) =>
        SqlWrites.Dry(_writer, parameters.Into?.Name ?? MessageValues.TableOf(SqlWrites.First(message)), message, writtenInFull: true, SqlWrites.Stored(parameters.Columns, message), context);

    private void Store(SqliteConnection connection, Message message, SqliteTransaction? transaction)
    {
        var table = parameters.Into?.Name ?? MessageValues.TableOf(message);
        var row = parameters.Columns.Count > 0 ? RowValues.Named(parameters.Columns, message) : RowValues.Own(message);
        var schema = _writer.Schema(connection, table, transaction) ?? _writer.Create(connection, table, row.Columns, transaction);

        var names = new List<string>();
        var values = new List<KeyValuePair<string, object>>();
        var missing = new List<string>();
        foreach (var value in row.Values)
        {
            if (schema.Find(value.Column) is not { } column)
            {
                if (!value.IsImplicit)
                    missing.Add(value.Column);
                continue;
            }
            if (SqliteColumnTypes.Default.WhyNot(value.Value, column.Declared) is { } why)
            {
                // A table someone else made from column=values may have an Id of its own, such as SQLite's row number,
                // which the message's Id, not asked for, leaves alone (Q774).
                if (value.IsImplicit && parameters.Columns.Count > 0)
                    continue;
                throw new RowException($"{value.Column} {why}.");
            }
            names.Add(column.Name);
            values.Add(new("@value_" + values.Count, value.Value.Stored));
        }
        if (missing.Count > 0)
        {
            throw new RowException(parameters.Columns.Count > 0
                ? $"{table} has no column called {SqlWrites.Join(missing)}."
                : $"{table} has no column for {SqlWrites.Join(missing)}. Add {(missing.Count == 1 ? "the column" : "the columns")} to {table}, mark {(missing.Count == 1 ? "the property" : "the properties")} [NotStored], or name the columns to store with column=value.");
        }
        if (names.Count == 0)
            throw new RowException($"{TableWriter.Describe(message)} has nothing to store in {table}: none of its values has a column there.");

        var sql = new StringBuilder("INSERT INTO ").Append(SqlText.Name(table)).Append(" (")
            .AppendJoin(", ", names.Select(SqlText.Name)).Append(") VALUES (")
            .AppendJoin(", ", values.Select(p => p.Key)).Append(')');
        var changing = names.Where(n => schema.Find(n) is { KeyPosition: 0 }).ToList();
        if (parameters.Existing == Existing.Ignore || (parameters.Existing == Existing.Update && changing.Count == 0))
            sql.Append(" ON CONFLICT DO NOTHING");
        else if (parameters.Existing == Existing.Update)
            sql.Append(" ON CONFLICT DO UPDATE SET ").AppendJoin(", ", changing.Select(n => $"{SqlText.Name(n)} = excluded.{SqlText.Name(n)}"));
        try
        {
            TableWriter.Execute(connection, sql.ToString(), transaction, values);
        }
        catch (SqliteException exception) when (exception.SqliteExtendedErrorCode is 1555 or 2067)
        {
            // SQLITE_CONSTRAINT_PRIMARYKEY or SQLITE_CONSTRAINT_UNIQUE: a row has this key already.
            throw new RowException($"{table} already has a row with {Clashing(exception, row.Values)}. existing=ignore keeps the row that's there, and existing=update changes it to this message's values.");
        }
    }

    // The clashing columns and the message's values for them, from SQLite's "UNIQUE constraint failed: Orders.OrderId".
    private static string Clashing(SqliteException exception, IReadOnlyList<ColumnValue> values)
    {
        var reason = TableWriter.Reason(exception);
        var at = reason.IndexOf("failed: ", StringComparison.Ordinal);
        if (at < 0)
            return "the same key";
        var columns = reason[(at + 8)..].Split(", ").Select(c => c[(c.LastIndexOf('.') + 1)..]).ToList();
        return SqlWrites.Join([.. columns.Select(c => values.FirstOrDefault(v => string.Equals(v.Column, c, StringComparison.OrdinalIgnoreCase)) is { } v
            ? $"{c} {Text(v.Value)}"
            : c)]);
    }

    private static string Text(StoredValue value) => value.Stored switch
    {
        DBNull => "null",
        string text => text,
        byte[] => "(bytes)",
        var other => Convert.ToString(other, System.Globalization.CultureInfo.InvariantCulture) ?? "",
    };

    /// <inheritdoc/>
    public void Dispose() => _writer.Dispose();
}

/// <summary>What <see cref="Insert"/> does with a row that has the message's key already (sql.md, Q770).</summary>
public enum Existing
{
    /// <summary>Emit an error that names the key, and leave the row as it is.</summary>
    Error,

    /// <summary>Leave the row as it is, without an error.</summary>
    Ignore,

    /// <summary>Change the row to the message's values: what SQL calls an upsert.</summary>
    Update,
}

/// <summary>Parameters for <see cref="Insert"/>.</summary>
public sealed record InsertParameters : IDatabaseParameters, ICheckedParameters
{
    /// <summary>
    /// The table, written after <c>into</c>: a name, as in <c>into Orders</c>, or text for one with spaces. Without it,
    /// the message's own: its type's <c>[Table]</c>, or its type's name.
    /// </summary>
    public TableName? Into { get; init; }

    /// <inheritdoc cref="QueryParameters.Database"/>
    public string? Database
    {
        get;
        init => field = value is null ? null : SqlDatabase.CheckName(value);
    }

    /// <inheritdoc cref="QueryParameters.File"/>
    public string? File { get; init; }

    /// <summary>What to do with a row that has the message's key already: <c>error</c> unless set, <c>ignore</c> or <c>update</c>.</summary>
    public Existing Existing { get; init; } = Existing.Error;

    /// <summary>
    /// The columns to store, as <c>column=value</c>s on the line, each worked out for the message; without any, the
    /// message's own values are stored by their names.
    /// </summary>
    public NamedValues Columns { get; init; } = NamedValues.None;

    /// <inheritdoc/>
    public string? WhyNot() => SqlDatabase.WhyNot(this);
}
