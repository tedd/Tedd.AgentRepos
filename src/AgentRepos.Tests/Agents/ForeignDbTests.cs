using System.Security.Cryptography;
using AgentRepos.Core.Agents;
using Microsoft.Data.Sqlite;

namespace AgentRepos.Tests.Agents;

public sealed class ForeignDbTests : IDisposable
{
    static readonly DateTime Old = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    readonly TestFolder _dir = new();
    public void Dispose() => _dir.Dispose();

    static void Exec(SqliteConnection c, string sql) { using var k = c.CreateCommand(); k.CommandText = sql; k.ExecuteNonQuery(); }
    static long Sum(SqliteConnection c) { using var k = c.CreateCommand(); k.CommandText = "SELECT sum(x) FROM t"; return (long)k.ExecuteScalar()!; }

    /// <summary>The files of a database whose owner ended without closing it.</summary>
    string Crashed(string afterwards)
    {
        var live = _dir["live/state.db"]; var dead = _dir["dead/state.db"];
        Directory.CreateDirectory(Path.GetDirectoryName(live)!); Directory.CreateDirectory(Path.GetDirectoryName(dead)!);
        using var c = new SqliteConnection($"Data Source={live};Pooling=False");
        c.Open();
        Exec(c, "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0; CREATE TABLE t(x); INSERT INTO t VALUES(40); PRAGMA wal_checkpoint(TRUNCATE); INSERT INTO t VALUES(2);" + afterwards);
        foreach (var x in (string[])["", "-wal", "-shm"])
        {
            using (var from = new FileStream(live + x, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) using (var to = File.Create(dead + x)) from.CopyTo(to);
            File.SetLastWriteTimeUtc(dead + x, Old);
        }
        return dead;
    }

    static string State(string file) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))) + File.GetLastWriteTimeUtc(file).Ticks;

    [Theory]
    [InlineData("", true)]
    [InlineData("PRAGMA wal_checkpoint(PASSIVE)", true)]
    [InlineData("PRAGMA wal_checkpoint(TRUNCATE)", false)]
    public void A_database_that_a_crash_left_is_read_and_stays_as_it_is(string afterwards, bool walHasData)
    {
        var db = Crashed(afterwards);
        Assert.Equal(walHasData, new FileInfo(db + "-wal").Length > 0);
        string[] files = [db, db + "-shm", db + "-wal"];
        var before = files.Select(State).ToList();
        for (int i = 0; i < 2; i++) Assert.Equal(42, ForeignDb.Read(db, Sum));
        Assert.Equal(before, files.Select(State));
        Assert.Equal(files, Directory.GetFiles(Path.GetDirectoryName(db)!).Order(StringComparer.Ordinal));
        // A damaged "-shm" is no problem, and is not repaired.
        File.WriteAllBytes(db + "-shm", new byte[32768]);
        Assert.Equal(42, ForeignDb.Read(db, Sum));
        Assert.All(File.ReadAllBytes(db + "-shm"), b => Assert.Equal(0, b));
    }

    /// <summary>The owner is in this process, so both use the same view of "-shm". Two processes were tested by hand.</summary>
    [Fact]
    public void New_data_of_an_owner_that_runs_is_seen_at_once()
    {
        var db = _dir["state.db"];
        using var c = new SqliteConnection($"Data Source={db};Pooling=False");
        c.Open();
        Exec(c, "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=20; CREATE TABLE t(x); INSERT INTO t VALUES(0);");
        for (int i = 1; i <= 100; i++)
        {
            Exec(c, "INSERT INTO t VALUES(1)");
            Assert.Equal(i, ForeignDb.Read(db, Sum));
        }
        Assert.Throws<SqliteException>(() => ForeignDb.Read(db, x => { Exec(x, "INSERT INTO t VALUES(1)"); return 0; }));
    }

    [Fact]
    public void A_closed_database_gets_no_side_files()
    {
        var db = _dir["foreign/state.db"];
        Directory.CreateDirectory(Path.GetDirectoryName(db)!);
        using (var c = new SqliteConnection($"Data Source={db};Pooling=False")) { c.Open(); Exec(c, "PRAGMA journal_mode=WAL; CREATE TABLE t(x); INSERT INTO t VALUES(42);"); }
        IEnumerable<string?> Files() => Directory.GetFiles(Path.GetDirectoryName(db)!).Select(Path.GetFileName);
        Assert.Equal(["state.db"], Files());
        Assert.Equal(42, ForeignDb.Read(db, c => { var v = Sum(c); Assert.Equal(["state.db"], Files()); return v; }));
        Assert.Equal(["state.db"], Files());
    }
}
