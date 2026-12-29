using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace Meep2.Modules;

/// <summary>
/// A connection whose SQL reaches only the database it opened, so a permission for one database is only for that one
/// (sql.md, Q938). SQL in a pipeline, or chosen by a message, could otherwise read any SQLite file with <c>ATTACH</c>,
/// write one with <c>VACUUM INTO</c>, and change SQLite for the whole process, or make files elsewhere, with a
/// <c>PRAGMA</c>.
/// </summary>
internal sealed class ConfinedConnection(string connectionString) : SqliteConnection(connectionString)
{
    // The PRAGMAs that take an argument to say what's asked about. Given one, any other sets something: hard_heap_limit
    // and temp_store_directory for every connection in the process, lock_proxy_file a file to make.
    private static readonly HashSet<string> Asking = new(StringComparer.OrdinalIgnoreCase)
    {
        "table_info", "table_xinfo", "table_list", "index_info", "index_xinfo", "index_list",
        "foreign_key_list", "foreign_key_check", "integrity_check", "quick_check",
    };

    /// <summary>Why <see cref="Confine"/> made SQLite refuse something, and what to do instead; or null if it hasn't.</summary>
    public string? Refused { get; private set; }

    /// <summary>
    /// Keeps the SQL run from now on to this database. Meep's own settings for the connection come before it.
    /// </summary>
    /// <exception cref="SqliteException">SQLite couldn't do it.</exception>
    public void Confine()
    {
        // SQLite asks the authorizer about each thing a statement would do as it prepares it. VACUUM attaches the file
        // it writes. The limit refuses the same, should SQLite ever attach something without asking.
        SqliteException.ThrowExceptionForRC(raw.sqlite3_set_authorizer(Handle, Authorise, null), Handle);
        _ = raw.sqlite3_limit(Handle, raw.SQLITE_LIMIT_ATTACHED, 0);
    }

    // What the texts are depends on the action: for ATTACH, the file; for PRAGMA, its name and its argument, if any.
    private int Authorise(object data, int action, utf8z first, utf8z second, utf8z database, utf8z inner)
    {
        switch (action)
        {
            case raw.SQLITE_ATTACH:
                Refused = "SQL here reaches only one database, so it can't use ATTACH or VACUUM. To use another, name it with database= or file= on a Query, Insert, Update or Delete of its own.";
                return raw.SQLITE_DENY;
            case raw.SQLITE_PRAGMA when second.utf8_to_string() is not null && first.utf8_to_string() is { } pragma && !Asking.Contains(pragma):
                Refused = $"PRAGMA {pragma} can't be set from a pipeline, since a setting can reach past its own database, to other pipelines or other files. SQL here can only ask with a PRAGMA, as in PRAGMA table_info(Orders).";
                return raw.SQLITE_DENY;
            default:
                return raw.SQLITE_OK;
        }
    }
}
