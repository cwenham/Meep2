using System.Text;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;
using Meep2.SDK.Tables;
using Microsoft.Data.Sqlite;

namespace Meep2.Modules;

/// <summary>
/// Changes rows of a SQLite table for each message. A passthrough module: messages carry on downstream straight away.
/// In Meeplang: <c>Update</c>, <c>Update Orders status="shipped"</c>, or
/// <c>Update Orders where "Customer = {msg.Customer}" status="on hold"</c>.
/// </summary>
/// <remarks>
/// <para>
/// Without a table, it's the message's own, as Insert finds it: a <see cref="Row"/>'s is the table it was read from
/// (sql.md, Q769). Without <c>where</c>, it changes the row with the message's key: the value of each of the table's
/// key columns from the message's member of that name (Q771). <c>where</c> picks the rows instead, with SQL whose
/// <c>{…}</c> holes are passed as parameters, as Query's are (Q762).
/// </para>
/// <para>
/// Without <c>column=value</c>s, it sets each column that has the name of one of the message's own values, other than
/// the key, and leaves the rest; with them, it sets only those. An update that finds no rows isn't an error, as in
/// SQL; Insert's <c>existing=update</c> adds a row that isn't there. A table that isn't there is an error (Q773).
/// </para>
/// <para>
/// A <see cref="Batched"/> message is taken as its messages, in one transaction (Q772). Each message must hold
/// <c>meep.data.write</c> for a database in Meep's folder, or <c>meep.files.write</c> for a file. An error that
/// reaches it is left for the error policy, since it names no row.
/// </para>
/// </remarks>
[Verb("Update")]
[Role(VerbRole.Outlet)]
[ChecksPermission(MeepPermissions.DataWrite, "the database it names, or the pipeline's own")]
[ChecksPermission(MeepPermissions.FilesWrite, "the database file= names")]
public sealed class Update(UpdateParameters parameters) : APassthrough<Message>, IDryTarget, IHasExit<UpdateParameters>, IDisposable
{
    /// <summary>The database, if anything stored is worked out from the message; which rows it picks isn't stored.</summary>
    public static Exit ExitWith(UpdateParameters parameters, bool forErrors)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        return !forErrors && SqlWrites.Stores(parameters.Columns) ? SqlDatabase.ExitOf(parameters) : Exit.None;
    }

    private readonly TableWriter _writer = new(parameters, "Update");

    /// <inheritdoc/>
    protected override ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken)
    {
        if (message is ErrorMessage error)
        {
            context.LeftAlone(error);
            return ValueTask.CompletedTask;
        }
        if (SqlWrites.Demand(_writer, message, parameters.Where?.WrittenInFull ?? true, SqlWrites.Stored(parameters.Columns, message), context))
            SqlWrites.Run(_writer, message, context, (connection, item, transaction) => Change(connection, item, transaction, context));
        return ValueTask.CompletedTask;
    }

    /// <summary>The table it would have changed, in the database it names, checked as it would be (Q445, Q446).</summary>
    public DryAction Dry(Message message, ModuleContext context) =>
        SqlWrites.Dry(_writer, parameters.Table?.Name ?? MessageValues.TableOf(SqlWrites.First(message)), message, parameters.Where?.WrittenInFull ?? true, SqlWrites.Stored(parameters.Columns, message), context);

    private void Change(SqliteConnection connection, Message message, SqliteTransaction? transaction, ModuleContext context)
    {
        var table = parameters.Table?.Name ?? MessageValues.TableOf(message);
        var schema = SqlWrites.Existing(_writer, connection, table, transaction, context);
        var named = parameters.Columns.Count > 0;
        var row = named ? RowValues.Named(parameters.Columns, message) : RowValues.Own(message);
        var changes = SqlWrites.Changes(row, schema, named, keyFindsRow: parameters.Where is null);
        if (changes.Count == 0)
            throw new RowException($"{TableWriter.Describe(message)} has nothing to change in {table}: none of its values, other than the key, has a column there. Name the columns to change with column=value.");
        var where = parameters.Where is { } condition ? TableWriter.WhereOf(condition, message) : _writer.KeyOf(message, schema, "the row to change", row);

        var sql = new StringBuilder("UPDATE ").Append(SqlText.Name(table)).Append(" SET ");
        var values = new List<KeyValuePair<string, object>>();
        foreach (var (column, value) in changes)
        {
            if (values.Count > 0)
                sql.Append(", ");
            var name = "@value_" + values.Count;
            sql.Append(SqlText.Name(column)).Append(" = ").Append(name);
            values.Add(new(name, value.Stored));
        }
        sql.Append(" WHERE ").Append(where.Text);
        values.AddRange(where.Values);
        TableWriter.Execute(connection, sql.ToString(), transaction, values);
    }

    /// <inheritdoc/>
    public void Dispose() => _writer.Dispose();
}

/// <summary>Parameters for <see cref="Update"/>.</summary>
public sealed record UpdateParameters : IDatabaseParameters, ICheckedParameters
{
    /// <summary>The table, written after the verb's name, as in <c>Update Orders</c>. Without it, the message's own.</summary>
    [Positional]
    public TableName? Table { get; init; }

    /// <summary>
    /// Which rows to change, as SQL's condition, written after <c>where</c>, with <c>{…}</c> holes for values from the
    /// message. Without it, the row with the message's key.
    /// </summary>
    public TextWithValues? Where
    {
        get;
        init => field = value is null ? null : SqlText.Checked(value);
    }

    /// <inheritdoc cref="QueryParameters.Database"/>
    public string? Database
    {
        get;
        init => field = value is null ? null : SqlDatabase.CheckName(value);
    }

    /// <inheritdoc cref="QueryParameters.File"/>
    public string? File { get; init; }

    /// <summary>
    /// The columns to set, as <c>column=value</c>s on the line, each worked out for the message; without any, each column
    /// named like one of the message's own values, other than the key.
    /// </summary>
    public NamedValues Columns { get; init; } = NamedValues.None;

    /// <inheritdoc/>
    public string? WhyNot() => SqlDatabase.WhyNot(this);
}
