using AgentRepos.Core.Model;
using Microsoft.Data.Sqlite;

namespace AgentRepos.Core.Agents;

/// <summary>
/// Opens SQLite databases of other programs and changes nothing: not the database, not its "-wal" and "-shm", and it creates no file.
/// A plain read-only open of a WAL database creates these two files, and after a crash of the owner it writes "-shm" again.
/// Thus: when both exist, "-shm" is opened read-only too, and SQLite builds the index of the WAL in memory when nobody else has it open.
/// Without them, immutable=1. A WAL without "-shm" was left by a crash. Its data is not seen until the owner opens the database again.
/// </summary>
public static class ForeignDb
{
    /// <param name="shared">Uses "-shm" like every other reader, which marks its position there. It has no data of the owner.</param>
    public static SqliteConnection Open(string path, bool shared = false)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("Database not found", path);
        bool sideFiles = File.Exists(path + "-wal") && File.Exists(path + "-shm");
        string uri = "file:///" + Uri.EscapeDataString(path.Replace('\\', '/')).Replace("%2F", "/").Replace("%3A", ":")
            + (!sideFiles ? "?mode=ro&immutable=1" : shared ? "?mode=ro" : "?mode=ro&readonly_shm=1");
        var c = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = uri, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 2
        }.ToString());
        try { c.Open(); return c; }
        catch { c.Dispose(); throw; }
    }

    /// <summary>
    /// Runs one short unit of work on a new connection. Repeats when the owner holds a lock (5, 6), changed the file below an
    /// immutable reader (11, 26) or writes into "-shm" at this moment (8).
    /// </summary>
    public static T Read<T>(string path, Func<SqliteConnection, T> work)
    {
        for (int busy = 0, refused = 0; ;)
        {
            // Two refusals: "-shm" needs a repair that a read-only user cannot do. Then read like every other program.
            try { using var db = Open(path, shared: refused == 2); return work(db); }
            catch (SqliteException e) when (refused < 2 && e.SqliteErrorCode is 8 or 14) { refused++; Thread.Sleep(20); }
            catch (SqliteException e) when (busy < 3 && e.SqliteErrorCode is 5 or 6 or 11 or 26) { Thread.Sleep(100 << busy++); }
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
