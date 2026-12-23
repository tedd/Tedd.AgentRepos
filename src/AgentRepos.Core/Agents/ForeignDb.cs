using AgentRepos.Core.Model;
using Microsoft.Data.Sqlite;

namespace AgentRepos.Core.Agents;

/// <summary>
/// Opens SQLite databases of other programs. The database and its "-wal" are never changed, and no file is created or deleted.
/// A plain read-only open of a WAL database creates "-wal" and "-shm" files beside it. With immutable=1 nothing is created, but
/// data in a live WAL is not seen. Thus: immutable when the WAL is missing or empty and the owner does not run, else read-only.
/// </summary>
/// <remarks>
/// An existing "-shm" can change: every reader of a WAL marks its position there, and after a crash of the owner the first reader
/// builds it again from "-wal". It has no data, and the owner does the same at its next start. A private copy would avoid this,
/// but some of these databases have several gigabytes.
/// </remarks>
public static class ForeignDb
{
    /// <param name="ownerRunning">True when the program that owns the database runs. Then its WAL can fill at any time.</param>
    public static SqliteConnection Open(string path, bool ownerRunning = false)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("Database not found", path);
        var wal = new FileInfo(path + "-wal");
        // Side files that exist already are not created by us. Without them, a read-only open creates them.
        bool sideFilesExist = wal.Exists && File.Exists(path + "-shm");
        // A WAL without "-shm" was left by a crash. Its data is not seen until the owner opens the database again.
        bool live = sideFilesExist && (wal.Length > 0 || ownerRunning);
        string uri = "file:///" + Uri.EscapeDataString(path.Replace('\\', '/')).Replace("%2F", "/").Replace("%3A", ":")
            + (live ? "?mode=ro" : "?mode=ro&immutable=1");
        var c = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = uri, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 2
        }.ToString());
        try { c.Open(); return c; }
        catch { c.Dispose(); throw; }
    }

    /// <summary>
    /// Runs one short unit of work on a new connection. Repeats when the owner holds a lock (5, 6) or changed
    /// the file below an immutable reader (11, 26).
    /// </summary>
    public static T Read<T>(string path, Func<SqliteConnection, T> work, bool ownerRunning = false)
    {
        for (int i = 0; ; i++)
        {
            try { using var db = Open(path, ownerRunning); return work(db); }
            catch (SqliteException e) when (i < 3 && e.SqliteErrorCode is 5 or 6 or 11 or 26) { Thread.Sleep(100 << i); }
        }
    }

    public static bool HasTable(SqliteConnection db, string table)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "select 1 from sqlite_master where type in ('table','view') and name=$n";
        cmd.Parameters.AddWithValue("$n", table);
        return cmd.ExecuteScalar() is not null;
    }

    public static bool IsProcessRunning(string name)
    {
        var p = System.Diagnostics.Process.GetProcessesByName(name);
        foreach (var x in p) x.Dispose();
        return p.Length > 0;
    }
}
