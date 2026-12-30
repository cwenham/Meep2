using System.Data;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;
using Meep2.SDK.Tables;
using Microsoft.Data.Sqlite;

namespace Meep2.Modules;

/// <summary>
/// Reads rows from a SQLite database with SQL and emits a <see cref="Row"/> for each, in order. In Meeplang:
/// <c>Query "SELECT * FROM Orders WHERE Customer = {msg.Customer}"</c>. Put <c>Batch</c> under it to take the rows as
/// one message.
/// </summary>
/// <remarks>
/// <para>
/// Each <c>{…}</c> hole in the SQL is worked out for the message and passed to SQLite as a parameter, never pasted into
/// the text, so nothing a message holds can change what the SQL says (sql.md, Q762). A hole stands for a value, so it's
/// written without quotes, and it can't be a table's or a column's name (Q763).
/// </para>
/// <para>
/// The database is opened read-only, so SQL that would change it fails (Q764): change it with Insert, Update and
/// Delete. The SQL reaches no other database or file, so <c>ATTACH</c> fails too, as does setting a <c>PRAGMA</c>
/// (Q938). A database or table that isn't there is an error, rather than an empty answer (Q773). <c>database=</c>
/// names one in Meep's folder, <c>file=</c> one anywhere else, and without either it's the pipeline's own, named after
/// it. Each message must hold <c>meep.data.read</c> for a database in Meep's folder, or <c>meep.files.read</c> for a
/// file; SQL a message chose, as in <c>Query msg.Sql</c>, must be trusted to the message itself (Q765).
/// </para>
/// <para>Errors that reach it are passed on.</para>
/// </remarks>
[Verb("Query")]
[Emits(typeof(Row))]
[StubbedWhenDry(DryRun.All)]
[ChecksPermission(MeepPermissions.DataRead, "the database it names, or the pipeline's own")]
[ChecksPermission(MeepPermissions.FilesRead, "the database file= names")]
public sealed class Query(QueryParameters parameters) : AInflection<Message>, IReadsFiles<QueryParameters>, IDisposable
{
    private SqlDatabase? _database;
    private ConfinedConnection? _connection;

    /// <summary>The database it reads: its rows are as sensitive as it's marked.</summary>
    public static FilePlace FilesWith(QueryParameters parameters) => SqlDatabase.PlaceOf(parameters);

    /// <inheritdoc/>
    protected override async ValueTask HandleAsync(Message message, ModuleContext context, CancellationToken cancellationToken)
    {
        if (message is ErrorMessage)
        {
            context.Emit(message);
            return;
        }

        SqlDatabase database;
        try
        {
            database = _database ??= SqlDatabase.For(parameters, context);
        }
        catch (InvalidOperationException exception)
        {
            context.EmitError(exception.Message, exception);
            return;
        }
        database.DemandRead(message, parameters.Sql.WrittenInFull, context);

        SqlCommandText sql;
        try
        {
            sql = SqlText.For(parameters.Sql, message);
        }
        catch (Exception exception) when (exception is EvaluationException or InvalidOperationException)
        {
            context.EmitError($"Query couldn't work out its SQL: {exception.Message}", exception);
            return;
        }

        try
        {
            if ((_connection ??= database.OpenToRead()) is not { } connection)
            {
                context.EmitError($"{database.Missing()} Insert makes one; Query doesn't.");
                return;
            }
            await ReadAsync(connection, sql, context, cancellationToken).ConfigureAwait(false);
        }
        catch (SqliteException exception)
        {
            var reason = _connection?.Refused ?? SqlText.Explain(TableWriter.Reason(exception), parameters.Sql);
            _connection?.Dispose();
            _connection = null;
            context.EmitError($"Query on {database.Describe()} failed: {reason}", exception);
        }
    }

    private static async Task ReadAsync(SqliteConnection connection, SqlCommandText sql, ModuleContext context, CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql.Text;
        for (var i = 0; i < sql.Values.Count; i++)
            command.Parameters.AddWithValue(SqlText.Placeholder(i), sql.Values[i]);
        using var reader = command.ExecuteReader();
        do
        {
            if (reader.FieldCount == 0)
                continue;
            var columns = new string[reader.FieldCount];
            for (var i = 0; i < columns.Length; i++)
                columns[i] = reader.GetName(i);
            var table = SourceTable(reader);
            while (reader.Read())
            {
                var values = new object?[columns.Length];
                for (var i = 0; i < values.Length; i++)
                    values[i] = SqliteColumnTypes.Default.Read(reader.GetValue(i), reader.GetDataTypeName(i));
                await context.WaitForRoomAsync(cancellationToken).ConfigureAwait(false);
                context.Emit(new Row(columns, values, table));
            }
        }
        while (reader.NextResult());
    }

    // The table every column came from, when they all came from one (Q769).
    private static string? SourceTable(SqliteDataReader reader)
    {
        string? table = null;
        foreach (DataRow column in reader.GetSchemaTable().Rows)
        {
            if (column["BaseTableName"] is not string name || name.Length == 0)
                return null;
            if (table is null)
                table = name;
            else if (!string.Equals(table, name, StringComparison.OrdinalIgnoreCase))
                return null;
        }
        return table;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _connection?.Dispose();
        _connection = null;
    }
}

/// <summary>Parameters for <see cref="Query"/>.</summary>
public sealed record QueryParameters : IDatabaseParameters, ICheckedParameters
{
    /// <summary>
    /// The SQL, usually a <c>SELECT</c>, with <c>{…}</c> holes for values from the message, which are passed to SQLite as
    /// parameters.
    /// </summary>
    [Positional]
    public required TextWithValues Sql
    {
        get;
        init => field = SqlText.Checked(value);
    }

    /// <summary>
    /// A database in Meep's folder, by name, which other pipelines can name too; the pipeline's own, named after it,
    /// unless this or <c>file</c> is set.
    /// </summary>
    public string? Database
    {
        get;
        init => field = value is null ? null : SqlDatabase.CheckName(value);
    }

    /// <summary>A database anywhere else, by its file, as in <c>"~/data/shop.db"</c>.</summary>
    public string? File { get; init; }

    /// <inheritdoc/>
    public string? WhyNot() => SqlDatabase.WhyNot(this);
}
