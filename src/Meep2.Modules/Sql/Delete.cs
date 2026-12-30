using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;
using Meep2.SDK.Tables;
using Microsoft.Data.Sqlite;

namespace Meep2.Modules;

/// <summary>
/// Deletes rows of a SQLite table for each message. A passthrough module: messages carry on downstream straight away.
/// In Meeplang: <c>Delete</c>, <c>Delete from Orders</c>, or
/// <c>Delete from Readings where "Taken &lt; datetime('now', '-7 days')"</c>.
/// </summary>
/// <remarks>
/// <para>
/// Without a table, it's the message's own, as Insert finds it: a <see cref="Row"/>'s is the table it was read from
/// (sql.md, Q769). Without <c>where</c>, it deletes the row with the message's key (Q771); <c>where</c> picks the rows
/// instead, with SQL whose <c>{…}</c> holes are passed as parameters, as Query's are (Q762). Deleting nothing isn't an
/// error, as in SQL; a table that isn't there is (Q773).
/// </para>
/// <para>
/// A <see cref="Batched"/> message is taken as its messages, in one transaction (Q772). Each message must hold
/// <c>meep.data.write</c> for a database in Meep's folder, or <c>meep.files.write</c> for a file. An error that
/// reaches it is left for the error policy, since it names no row.
/// </para>
/// </remarks>
[Verb("Delete")]
[Role(VerbRole.Outlet)]
[ChecksPermission(MeepPermissions.DataWrite, "the database it names, or the pipeline's own")]
[ChecksPermission(MeepPermissions.FilesWrite, "the database file= names")]
public sealed class Delete(DeleteParameters parameters) : APassthrough<Message>, IDryTarget, IHasExit<DeleteParameters>, IDisposable
{
    /// <summary>Nowhere: it takes rows away, and keeps nothing of the message that picked them.</summary>
    public static Exit ExitWith(DeleteParameters parameters, bool forErrors) => Exit.None;

    private readonly TableWriter _writer = new(parameters, "Delete");

    /// <inheritdoc/>
    protected override ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken)
    {
        if (message is ErrorMessage error)
        {
            context.LeftAlone(error);
            return ValueTask.CompletedTask;
        }
        if (SqlWrites.Demand(_writer, message, parameters.Where?.WrittenInFull ?? true, Sensitivity.Benign, context))
            SqlWrites.Run(_writer, message, context, (connection, item, transaction) => Remove(connection, item, transaction, context));
        return ValueTask.CompletedTask;
    }

    /// <summary>The table it would have deleted from, in the database it names, checked as it would be (Q445, Q446).</summary>
    public DryAction Dry(Message message, ModuleContext context) =>
        SqlWrites.Dry(_writer, parameters.From?.Name ?? MessageValues.TableOf(SqlWrites.First(message)), message, parameters.Where?.WrittenInFull ?? true, Sensitivity.Benign, context);

    private void Remove(SqliteConnection connection, Message message, SqliteTransaction? transaction, ModuleContext context)
    {
        var table = parameters.From?.Name ?? MessageValues.TableOf(message);
        var schema = SqlWrites.Existing(_writer, connection, table, transaction, context);
        var where = parameters.Where is { } condition ? TableWriter.WhereOf(condition, message) : _writer.KeyOf(message, schema, "the row to delete");
        TableWriter.Execute(connection, $"DELETE FROM {SqlText.Name(table)} WHERE {where.Text}", transaction, where.Values);
    }

    /// <inheritdoc/>
    public void Dispose() => _writer.Dispose();
}

/// <summary>Parameters for <see cref="Delete"/>.</summary>
public sealed record DeleteParameters : IDatabaseParameters, ICheckedParameters
{
    /// <summary>The table, written after <c>from</c>, as in <c>Delete from Orders</c>. Without it, the message's own.</summary>
    public TableName? From { get; init; }

    /// <summary>
    /// Which rows to delete, as SQL's condition, written after <c>where</c>, with <c>{…}</c> holes for values from the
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

    /// <inheritdoc/>
    public string? WhyNot() => SqlDatabase.WhyNot(this);
}
