using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;
using Meep2.SDK.Tables;
using Meep2.Shared;
using Microsoft.Data.Sqlite;

namespace Meep2.Modules;

/// <summary>What Query, Insert, Update and Delete take to say which database (sql.md, Q760).</summary>
internal interface IDatabaseParameters
{
    /// <summary>A database in Meep's folder, by name; or null.</summary>
    string? Database { get; }

    /// <summary>A database anywhere else, by its file; or null.</summary>
    string? File { get; }
}

/// <summary>
/// The database a module reads or writes (sql.md, Q760): one in Meep's folder by name, <c>databases/&lt;name&gt;.sqlite</c>,
/// checked with <c>meep.data.read</c> or <c>meep.data.write</c> scoped by the name; one anywhere else by its file,
/// checked with <c>meep.files.read</c> or <c>meep.files.write</c>; or, with neither named, the pipeline's own, named after it.
/// </summary>
/// <remarks>
/// Its connections are confined to it (Q938). They aren't pooled, since SQLite keeps what SQL leaves on a connection, such
/// as a temporary view named like a table, and a pool would hand it to the next pipeline to open the database (Q939).
/// </remarks>
internal sealed class SqlDatabase
{
    private SqlDatabase(string name, string path, bool inMeepFolder)
    {
        Name = name;
        Path = path;
        InMeepFolder = inMeepFolder;
    }

    /// <summary>What it's called in errors: its name, or its file.</summary>
    public string Name { get; }

    /// <summary>Its file's full path.</summary>
    public string Path { get; }

    /// <summary>Whether it's one of Meep's own, in its folder, rather than a file named with <c>file=</c>.</summary>
    public bool InMeepFolder { get; }

    /// <summary>
    /// The name a database in Meep's folder is given by, if it can be one: letters, digits, spaces and most punctuation,
    /// but nothing that would make it a path.
    /// </summary>
    /// <exception cref="ArgumentException">It can't.</exception>
    public static string CheckName(string name) => DatabaseNames.Check(name);

    /// <summary>Why <c>database=</c> and <c>file=</c> together can't be taken, or null.</summary>
    public static string? WhyNot(IDatabaseParameters parameters) =>
        parameters.Database is not null && parameters.File is not null ? "takes database= for a database in Meep's folder, or file= for one anywhere else, not both" : null;

    /// <summary>The database a module's parameters name, for its pipeline.</summary>
    /// <exception cref="InvalidOperationException">It names none, and the pipeline has no Meep folder for its own.</exception>
    public static SqlDatabase For(IDatabaseParameters parameters, ModuleContext context)
    {
        if (parameters.File is { } file)
        {
            var path = Paths.Expand(file);
            return new SqlDatabase(path, path, inMeepFolder: false);
        }
        // A line's own, then the pipeline's under defaults (Q777), then one named after the pipeline.
        var name = parameters.Database ?? context.Database ?? DatabaseNames.For(context.PipelineName);
        string folder;
        try
        {
            folder = context.MeepFolder;
        }
        catch (NotSupportedException exception)
        {
            throw new InvalidOperationException($"This pipeline has no Meep folder to keep the database {name} in. Name a file for it with file=.", exception);
        }
        return new SqlDatabase(name, DatabaseNames.FileOf(folder, name), inMeepFolder: true);
    }

    /// <summary>
    /// Refuses <paramref name="message"/> unless it may read the database: <c>meep.data.read</c> for one in Meep's
    /// folder, <c>meep.files.read</c> for a file. <paramref name="writtenInFull"/> says whether the pipeline wrote what
    /// decides what's read, SQL and all, so a message from outside can trigger it without being trusted with it (Q765).
    /// </summary>
    /// <exception cref="PermissionDeniedException">It may not.</exception>
    public void DemandRead(Message message, bool writtenInFull, ModuleContext context)
    {
        if (InMeepFolder)
            context.Demand(MeepPermissions.DataRead, message, Name, writtenInFull: writtenInFull);
        else
            context.DemandFile(MeepPermissions.FilesRead, message, Path, writtenInFull: writtenInFull);
        // Everything read from it is as sensitive as it's marked, joins and sums included (Q855).
        context.Taken(context.SensitivityOf(Path));
    }

    /// <summary>
    /// Refuses <paramref name="message"/> unless it may write the database, as <see cref="DemandRead"/> does for reading,
    /// and what's <paramref name="stored"/> isn't too sensitive to be kept there (sensitivity.md, Q848).
    /// </summary>
    /// <param name="message">The message.</param>
    /// <param name="writtenInFull">Whether the pipeline wrote what decides what's changed, SQL and all.</param>
    /// <param name="stored">How sensitive what's stored is: the message's level, or benign if the pipeline wrote every value.</param>
    /// <param name="context">The module's context.</param>
    /// <exception cref="PermissionDeniedException">It may not.</exception>
    /// <exception cref="NotClearedException">It's too sensitive.</exception>
    public void DemandWrite(Message message, bool writtenInFull, Sensitivity stored, ModuleContext context)
    {
        if (InMeepFolder)
            context.Demand(MeepPermissions.DataWrite, message, Name, writtenInFull: writtenInFull);
        else
            context.DemandFile(MeepPermissions.FilesWrite, message, Path, writtenInFull: writtenInFull);
        context.DemandClear(stored, Exit.Disk(File, Describe(), writtenInFull: true));
    }

    /// <summary>Whether a file or folder made for <paramref name="message"/> is for the person running Meep alone, as the message or the database's mark says.</summary>
    public bool KeptPrivate(Message message, ModuleContext context) => MessageFiles.KeptPrivate(message, Path, context);

    private FilePlace File => InMeepFolder ? FilePlace.Database(Name) : FilePlace.DatabaseFile(Path);

    /// <summary>The database a line's parameters name, before any message comes.</summary>
    public static FilePlace PlaceOf(IDatabaseParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        return parameters.File is { } file ? FilePlace.DatabaseFile(file) : FilePlace.Database(parameters.Database ?? "");
    }

    /// <summary>Where a line's parameters say it writes, before any message comes.</summary>
    public static Exit ExitOf(IDatabaseParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        return Exit.Disk(PlaceOf(parameters), (parameters.File ?? parameters.Database) is { } name ? $"database {name}" : "", writtenInFull: true);
    }

    /// <summary>
    /// Opens it to write, making it if it isn't there, and its folder too. A database Meep makes, or keeps in its folder,
    /// is put in write-ahead mode, so readers and a writer don't wait for each other, with commits that wait for the
    /// disk only at checkpoints: the fastest safe mode on a Pi's SD card. A file Meep didn't make keeps the mode it has.
    /// </summary>
    /// <param name="keptPrivate">
    /// Whether a file or folder it makes is for the person running Meep alone, as for a message that's compromising or
    /// above (sensitivity.md, Q848). SQLite gives the files it keeps beside a database the database's own permissions.
    /// </param>
    /// <exception cref="SqliteException">SQLite couldn't open or make it.</exception>
    /// <exception cref="IOException">Its folder couldn't be made.</exception>
    public ConfinedConnection OpenToWrite(bool keptPrivate = false)
    {
        var existed = System.IO.File.Exists(Path);
        MessageFiles.MakeFolder(Path, keptPrivate);
        if (keptPrivate && !existed)
        {
            // SQLite would make it readable by others; it takes an empty file for a new database.
            using (new FileStream(Path, PrivateFolders.NewFile(FileMode.OpenOrCreate)))
            {
            }
        }
        var connection = new ConfinedConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            ForeignKeys = true,
            Pooling = false,
        }.ToString());
        try
        {
            connection.Open();
            var mode = Scalar(connection, "PRAGMA journal_mode") as string;
            if ((InMeepFolder || !existed) && !string.Equals(mode, "wal", StringComparison.OrdinalIgnoreCase))
                mode = Scalar(connection, "PRAGMA journal_mode=WAL") as string;
            if (string.Equals(mode, "wal", StringComparison.OrdinalIgnoreCase))
                Execute(connection, "PRAGMA synchronous=NORMAL");
            connection.Confine();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Opens it to read only, so nothing run through the connection can change it (Q764); or null if it isn't there,
    /// since reading doesn't make a database (Q773).
    /// </summary>
    /// <exception cref="SqliteException">SQLite couldn't open it.</exception>
    public ConfinedConnection? OpenToRead()
    {
        if (!System.IO.File.Exists(Path))
            return null;
        var connection = new ConfinedConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path,
            Mode = SqliteOpenMode.ReadOnly,
            ForeignKeys = true,
            Pooling = false,
        }.ToString());
        try
        {
            connection.Open();
            connection.Confine();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    /// <summary>What it is, for errors: <c>database shop</c>, or <c>database ~/data/shop.db</c> for a file.</summary>
    public string Describe() => $"database {Name}";

    /// <summary>A sentence saying it isn't there, and where it was looked for.</summary>
    public string Missing() =>
        InMeepFolder ? $"There's no database called {Name} yet ({Path})." : $"There's no database at {Path}.";

    private static object? Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
