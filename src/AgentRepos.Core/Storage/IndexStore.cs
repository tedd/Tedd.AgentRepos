using System.Collections.Concurrent;
using System.Globalization;
using AgentRepos.Core.Model;
using Microsoft.Data.Sqlite;

namespace AgentRepos.Core.Storage;

/// <summary>
/// The app's own database: conversations and messages of all agents with full-text search, token counts, evidence for the
/// attribution, activity, to-do marks and cached snapshots. One writer at a time, readers run in parallel (WAL).
/// </summary>
public sealed partial class IndexStore : IDisposable
{
    /// <summary>Read the remarks of <see cref="Create"/> before you raise it.</summary>
    const int SchemaVersion = 2;
    readonly string _connectionString;
    readonly Lock _writeLock = new(), _importLock = new();
    readonly SqliteConnection _writer;
    readonly ConcurrentBag<SqliteConnection> _readers = [];
    readonly ConcurrentDictionary<(string Agent, string SourceId), long> _ids = new();
    long _version = 1, _recordsVersion = 1;
    bool _disposed;

    public string FilePath { get; }

    /// <summary>Raised after a commit with agent data. The argument has the ids of the main conversations that changed.</summary>
    public event Action<IReadOnlyCollection<long>>? ConversationsChanged;

    public IndexStore(string filePath)
    {
        FilePath = filePath;
        _refActions = new(this, c => Query(c, RefActionSql, MapAction));
        _worktrees = new(this, c => Query(c, WorktreeSql, MapWorktree));
        _links = new(this, c => Query(c, LinkSql, MapLink));
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(filePath))!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = filePath, Pooling = false, DefaultTimeout = 30 }.ToString();
        _writer = OpenConnection(cacheKb: 16384);
        try
        {
            // Checkpoint does the usual work. The limit here is for a day with many other writes and no import.
            Exec(_writer, "PRAGMA journal_mode=WAL; PRAGMA journal_size_limit=67108864; PRAGMA wal_autocheckpoint=16000;");
            long v = Convert.ToInt64(Scalar(_writer, "PRAGMA user_version"));
            if (v > SchemaVersion) throw new InvalidOperationException($"The index was written by a newer version of AgentRepos (schema {v}).");
            if (v < SchemaVersion) Create(_writer, wasUsed: v > 0);
            if (Scalar(_writer, "SELECT 1 FROM kv WHERE key='" + CompactKey + "'") is not null) Compact(_writer);
        }
        catch { _writer.Dispose(); throw; }
    }

    const string CompactKey = "index.compact";
    /// <summary>What nobody can give again: the user's marks, when an item was seen first, and what happened.</summary>
    static readonly string[] Kept = ["todo_mark", "ref_item", "activity"];

    /// <summary>
    /// Makes the tables. The index of an older version is not converted: only the tables in <see cref="Kept"/> stay, and the chats are read again.
    /// This loses what the agents have deleted since then: chats with their git commands and tokens, and entries of their worktree lists. Then a
    /// branch of such a chat has "No agent record found". No released version had an index of version 1, so this was accepted for version 2.
    /// </summary>
    /// <remarks>
    /// Before <see cref="SchemaVersion"/> is raised again: convert the conversations whose "source_path" does not exist any more, with all rows that have
    /// their id, all rows of agent_worktree, and the worktree list of Claude in agent_state. Hide the secrets in their texts again.
    /// </remarks>
    static void Create(SqliteConnection c, bool wasUsed)
    {
        // Name and type of each column. A table that had another shape starts empty.
        List<string> Shape(string table) => Query(c, "SELECT name||' '||type||' '||\"notnull\"||' '||coalesce(dflt_value,'')||' '||pk FROM pragma_table_info($t)", r => r.GetString(0), ("$t", table));
        List<string> Names(string where) => Query(c, "SELECT name FROM sqlite_master WHERE name NOT LIKE 'sqlite!_%' ESCAPE '!' AND " + where, r => r.GetString(0));

        using var tx = c.BeginTransaction();
        foreach (var t in Names("sql LIKE 'CREATE VIRTUAL TABLE%'")) Exec(c, $"DROP TABLE \"{t}\""); // also drops the tables that belong to it
        foreach (var t in Names("type='table'")) if (!Kept.Contains(t)) Exec(c, $"DROP TABLE \"{t}\"");
        foreach (var i in Names("type='index'")) Exec(c, $"DROP INDEX \"{i}\"");
        var kept = Names("type='table'");
        foreach (var t in kept) Exec(c, $"ALTER TABLE {t} RENAME TO old_{t}");
        Exec(c, Schema);
        foreach (var t in kept)
        {
            if (Shape(t).SequenceEqual(Shape("old_" + t))) Exec(c, $"INSERT INTO {t} SELECT * FROM old_{t}");
            Exec(c, "DROP TABLE old_" + t);
        }
        if (wasUsed) Exec(c, $"INSERT INTO kv VALUES('{CompactKey}','')");
        Exec(c, "PRAGMA user_version=" + SchemaVersion);
        tx.Commit();
    }

    /// <summary>Removes the deleted texts from the file. Not possible in the transaction before, so a mark in the table kv says that it is not done yet.</summary>
    static void Compact(SqliteConnection c)
    {
        try { Exec(c, $"VACUUM; DELETE FROM kv WHERE key='{CompactKey}'; PRAGMA wal_checkpoint(TRUNCATE);"); }
        catch (SqliteException e) { AppLog.Error("index", e); } // no space on the drive: again at the next start
    }

    /// <summary>Reader connections that stay open. More of them exist only for a short time. Each one costs memory.</summary>
    const int KeptReaders = 4;

    SqliteConnection OpenConnection(int cacheKb)
    {
        var c = new SqliteConnection(_connectionString);
        c.Open();
        Exec(c, "PRAGMA synchronous=NORMAL; PRAGMA foreign_keys=OFF; PRAGMA temp_store=MEMORY; PRAGMA mmap_size=268435456; PRAGMA cache_size=-" + cacheKb);
        return c;
    }

    /// <summary>Runs a query on a reader connection.</summary>
    T Read<T>(Func<SqliteConnection, T> work)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_readers.TryTake(out var c)) c = OpenConnection(cacheKb: 2048);
        try { return work(c); }
        finally { if (_disposed || _readers.Count >= KeptReaders) c.Dispose(); else _readers.Add(c); }
    }

    T Write<T>(Func<SqliteConnection, T> work)
    {
        lock (_writeLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var tx = _writer.BeginTransaction();
            var r = work(_writer);
            tx.Commit();
            return r;
        }
    }

    void Write(Action<SqliteConnection> work) => Write<object?>(c => { work(c); return null; });

    /// <summary>
    /// Moves the write-ahead log into the database file when it has 16 MB. SQLite would do this in the commit that fills the log.
    /// But it flushes the drive, which takes seconds when other programs write a lot, and until then nobody else could write.
    /// </summary>
    void Checkpoint()
    {
        const int Look = -1, Passive = 0, Pages = 4000;
        Read(c =>
        {
            // An error is not important: the log stays, and the next import tries it again.
            int Run(int mode, out int all) { SQLitePCL.raw.sqlite3_wal_checkpoint_v2(c.Handle, "main", mode, out all, out int moved); return all - moved; }
            if (Run(Look, out _) < Pages) return false;
            Run(Passive, out _);
            // Pages that were written meanwhile keep the log from starting at its begin again. They are few, so nobody waits long for them.
            if (Run(Look, out int size) > 0 && size > 2 * Pages) lock (_writeLock) Run(Passive, out _);
            return true;
        });
    }

    public void Dispose()
    {
        lock (_writeLock)
        {
            if (_disposed) return;
            _disposed = true;
            try { Exec(_writer, "PRAGMA optimize; PRAGMA wal_checkpoint(TRUNCATE);"); } catch (SqliteException) { }
            _writer.Dispose();
        }
        while (_readers.TryTake(out var c)) c.Dispose();
    }

    const string Schema = """
        CREATE TABLE conversation(
          id INTEGER PRIMARY KEY, agent TEXT NOT NULL, source_id TEXT NOT NULL, parent_source_id TEXT, root_id INTEGER NOT NULL DEFAULT 0,
          kind INTEGER NOT NULL DEFAULT 0, title TEXT, model TEXT, folder TEXT, branch TEXT, remote_url TEXT, started_ms INTEGER, last_ms INTEGER,
          archived INTEGER NOT NULL DEFAULT 0, source_path TEXT, tokens INTEGER NOT NULL DEFAULT 0, note TEXT,
          user_count INTEGER NOT NULL DEFAULT 0, assistant_count INTEGER NOT NULL DEFAULT 0, UNIQUE(agent, source_id));
        CREATE INDEX ix_conversation_root ON conversation(root_id);
        CREATE INDEX ix_conversation_last ON conversation(kind, last_ms);

        CREATE TABLE message(
          id INTEGER PRIMARY KEY, conversation_id INTEGER NOT NULL, key_hash INTEGER NOT NULL, seq INTEGER NOT NULL, role INTEGER NOT NULL,
          at_ms INTEGER, text TEXT NOT NULL, UNIQUE(conversation_id, key_hash));
        CREATE INDEX ix_message_seq ON message(conversation_id, seq, id);
        -- For the search: the newest messages first. Some agents store texts without a time.
        CREATE INDEX ix_message_at ON message(at_ms) WHERE role<2 AND at_ms IS NOT NULL;
        CREATE INDEX ix_message_undated ON message(conversation_id) WHERE role<2 AND at_ms IS NULL;

        CREATE VIRTUAL TABLE message_fts USING fts5(text, content='message', content_rowid='id', tokenize='unicode61 remove_diacritics 2', prefix='2 3');
        CREATE TRIGGER message_ai AFTER INSERT ON message WHEN new.role < 2 BEGIN INSERT INTO message_fts(rowid, text) VALUES(new.id, new.text); END;
        CREATE TRIGGER message_ad AFTER DELETE ON message WHEN old.role < 2 BEGIN INSERT INTO message_fts(message_fts, rowid, text) VALUES('delete', old.id, old.text); END;
        CREATE TRIGGER message_au AFTER UPDATE OF text ON message WHEN old.role < 2 AND old.text IS NOT new.text BEGIN
          INSERT INTO message_fts(message_fts, rowid, text) VALUES('delete', old.id, old.text);
          INSERT INTO message_fts(rowid, text) VALUES(new.id, new.text); END;

        CREATE TABLE usage(
          key_hash INTEGER PRIMARY KEY, conversation_id INTEGER NOT NULL, agent TEXT NOT NULL, model TEXT, at_ms INTEGER,
          input INTEGER NOT NULL, cache_write INTEGER NOT NULL, cache_read INTEGER NOT NULL, output INTEGER NOT NULL, owner_rank INTEGER NOT NULL);
        CREATE INDEX ix_usage_conversation ON usage(conversation_id);

        -- Token sums per hour. The triggers keep them, because a sum over all calls takes half a second and the overview needs it often.
        CREATE TABLE usage_hour(agent TEXT NOT NULL, hour INTEGER NOT NULL, input INTEGER NOT NULL, cache_write INTEGER NOT NULL, cache_read INTEGER NOT NULL, output INTEGER NOT NULL,
          PRIMARY KEY(agent, hour)) WITHOUT ROWID;
        CREATE TRIGGER usage_ai AFTER INSERT ON usage BEGIN
          INSERT INTO usage_hour VALUES(new.agent, coalesce(new.at_ms,0)/3600000, new.input, new.cache_write, new.cache_read, new.output)
          ON CONFLICT(agent, hour) DO UPDATE SET input=input+excluded.input, cache_write=cache_write+excluded.cache_write, cache_read=cache_read+excluded.cache_read, output=output+excluded.output; END;
        CREATE TRIGGER usage_ad AFTER DELETE ON usage BEGIN
          UPDATE usage_hour SET input=input-old.input, cache_write=cache_write-old.cache_write, cache_read=cache_read-old.cache_read, output=output-old.output
          WHERE agent=old.agent AND hour=coalesce(old.at_ms,0)/3600000; END;
        CREATE TRIGGER usage_au AFTER UPDATE ON usage
          WHEN (old.at_ms, old.input, old.cache_write, old.cache_read, old.output) IS NOT (new.at_ms, new.input, new.cache_write, new.cache_read, new.output) BEGIN
          UPDATE usage_hour SET input=input-old.input, cache_write=cache_write-old.cache_write, cache_read=cache_read-old.cache_read, output=output-old.output
          WHERE agent=old.agent AND hour=coalesce(old.at_ms,0)/3600000;
          INSERT INTO usage_hour VALUES(new.agent, coalesce(new.at_ms,0)/3600000, new.input, new.cache_write, new.cache_read, new.output)
          ON CONFLICT(agent, hour) DO UPDATE SET input=input+excluded.input, cache_write=cache_write+excluded.cache_write, cache_read=cache_read+excluded.cache_read, output=output+excluded.output; END;

        CREATE TABLE path_use(
          conversation_id INTEGER NOT NULL, use INTEGER NOT NULL, path_key TEXT NOT NULL, first_ms INTEGER, last_ms INTEGER, count INTEGER NOT NULL,
          PRIMARY KEY(conversation_id, use, path_key)) WITHOUT ROWID;
        CREATE INDEX ix_path_use ON path_use(path_key, use);

        CREATE TABLE git_action(
          conversation_id INTEGER NOT NULL, key_hash INTEGER NOT NULL, verb INTEGER NOT NULL, branch TEXT, path_key TEXT, folder_key TEXT,
          started_ms INTEGER, ended_ms INTEGER, succeeded INTEGER, is_dynamic INTEGER NOT NULL, confirmed INTEGER NOT NULL, command TEXT NOT NULL,
          PRIMARY KEY(conversation_id, key_hash)) WITHOUT ROWID;
        CREATE INDEX ix_git_action ON git_action(verb, started_ms);

        CREATE TABLE commit_claim(conversation_id INTEGER NOT NULL, sha TEXT NOT NULL, branch TEXT, folder_key TEXT, at_ms INTEGER,
          PRIMARY KEY(sha, conversation_id)) WITHOUT ROWID;

        CREATE TABLE agent_worktree(agent TEXT NOT NULL, path_key TEXT NOT NULL, created_ms INTEGER NOT NULL, branch TEXT, source_branch TEXT,
          repo_key TEXT, source_id TEXT, registry TEXT NOT NULL, risk_ms INTEGER, PRIMARY KEY(agent, path_key, created_ms)) WITHOUT ROWID;
        CREATE TABLE branch_link(conversation_id INTEGER NOT NULL, branch TEXT NOT NULL, repo_key TEXT NOT NULL DEFAULT '', relation INTEGER NOT NULL, at_ms INTEGER,
          PRIMARY KEY(conversation_id, branch, repo_key, relation)) WITHOUT ROWID;
        CREATE TABLE pull_request(conversation_id INTEGER NOT NULL, url TEXT NOT NULL, number INTEGER NOT NULL, repository TEXT, branch TEXT, state TEXT, at_ms INTEGER,
          PRIMARY KEY(url, conversation_id)) WITHOUT ROWID;

        CREATE TABLE quota(agent TEXT NOT NULL, window TEXT NOT NULL, label TEXT NOT NULL, used REAL, resets_ms INTEGER, estimated INTEGER NOT NULL,
          reached INTEGER NOT NULL, as_of_ms INTEGER NOT NULL, note TEXT, PRIMARY KEY(agent, window)) WITHOUT ROWID;
        CREATE TABLE file_cursor(agent TEXT NOT NULL, path TEXT NOT NULL, size INTEGER NOT NULL, offset INTEGER NOT NULL, file_id TEXT NOT NULL,
          head_length INTEGER NOT NULL, head_hash TEXT NOT NULL, write_ticks INTEGER NOT NULL, state TEXT, PRIMARY KEY(agent, path)) WITHOUT ROWID;
        CREATE TABLE agent_state(agent TEXT NOT NULL, key TEXT NOT NULL, value TEXT NOT NULL, PRIMARY KEY(agent, key)) WITHOUT ROWID;

        CREATE TABLE conversation_repo(repo_id TEXT NOT NULL, conversation_id INTEGER NOT NULL, weight INTEGER NOT NULL,
          PRIMARY KEY(repo_id, conversation_id)) WITHOUT ROWID;
        CREATE INDEX ix_conversation_repo ON conversation_repo(conversation_id);

        CREATE TABLE ref_item(repo_id TEXT NOT NULL, item_key TEXT NOT NULL, created_ms INTEGER, created_source INTEGER NOT NULL, first_seen_ms INTEGER NOT NULL,
          last_tip TEXT, path_key TEXT, former TEXT, gone_ms INTEGER, PRIMARY KEY(repo_id, item_key)) WITHOUT ROWID;
        CREATE TABLE activity(id INTEGER PRIMARY KEY, repo_id TEXT NOT NULL, kind INTEGER NOT NULL, item_key TEXT NOT NULL, name TEXT NOT NULL,
          agent TEXT, agent_level INTEGER NOT NULL, at_ms INTEGER NOT NULL, detail TEXT);
        CREATE INDEX ix_activity ON activity(at_ms);
        CREATE TABLE todo_mark(repo_id TEXT NOT NULL, item_key TEXT NOT NULL, fingerprint TEXT NOT NULL, state INTEGER NOT NULL, until_ms INTEGER,
          PRIMARY KEY(repo_id, item_key)) WITHOUT ROWID;
        CREATE TABLE merge_verdict(repo_key TEXT NOT NULL, tip TEXT NOT NULL, base TEXT NOT NULL, state INTEGER NOT NULL, merged_commit TEXT, conflicts INTEGER,
          at_ms INTEGER NOT NULL, basis TEXT, PRIMARY KEY(repo_key, tip, base)) WITHOUT ROWID;
        CREATE TABLE snapshot(repo_id TEXT PRIMARY KEY, json TEXT NOT NULL) WITHOUT ROWID;
        CREATE TABLE kv(key TEXT PRIMARY KEY, value TEXT NOT NULL) WITHOUT ROWID;
        """;

    // ---------- helpers ----------

    static void Exec(SqliteConnection c, string sql) { using var k = c.CreateCommand(); k.CommandText = sql; k.ExecuteNonQuery(); }
    static object? Scalar(SqliteConnection c, string sql, params (string Name, object? Value)[] args)
    { using var k = Command(c, sql, args); return k.ExecuteScalar(); }
    static int Exec(SqliteConnection c, string sql, params (string Name, object? Value)[] args)
    { using var k = Command(c, sql, args); return k.ExecuteNonQuery(); }

    static SqliteCommand Command(SqliteConnection c, string sql, params (string Name, object? Value)[] args)
    {
        var k = c.CreateCommand();
        k.CommandText = sql;
        foreach (var (n, v) in args) k.Parameters.AddWithValue(n, v ?? DBNull.Value);
        return k;
    }

    static List<T> Query<T>(SqliteConnection c, string sql, Func<SqliteDataReader, T> map, params (string Name, object? Value)[] args)
    {
        using var k = Command(c, sql, args);
        using var r = k.ExecuteReader();
        var l = new List<T>();
        while (r.Read()) l.Add(map(r));
        return l;
    }

    static string? Str(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
    static long? Long(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetInt64(i);
    static DateTimeOffset? Time(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : FromMs(r.GetInt64(i));
    internal static DateTimeOffset FromMs(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms);
    internal static long? Ms(DateTimeOffset? t) => t?.ToUnixTimeMilliseconds();

    /// <summary>FNV-1a, 64 bit. Stable between runs. Keeps the unique indexes small.</summary>
    internal static long Hash(string s)
    {
        ulong h = 14695981039346656037;
        foreach (char ch in s) { h = (h ^ (byte)ch) * 1099511628211; h = (h ^ (byte)(ch >> 8)) * 1099511628211; }
        return unchecked((long)h);
    }

    /// <summary>Upper limit for a range query over all paths below a folder key. '0' follows '/' in ASCII.</summary>
    static string AfterFolder(string folderKey) => folderKey + "0";

    // ---------- key/value and snapshots ----------

    public string? GetValue(string key) => Read(c => Scalar(c, "SELECT value FROM kv WHERE key=$k", ("$k", key)) as string);
    public void SetValue(string key, string? value) => Write(c =>
    {
        if (value is null) Exec(c, "DELETE FROM kv WHERE key=$k", ("$k", key));
        else Exec(c, "INSERT INTO kv VALUES($k,$v) ON CONFLICT(key) DO UPDATE SET value=excluded.value", ("$k", key), ("$v", value));
    });

    public IReadOnlyDictionary<string, string> LoadSnapshots() =>
        Read(c => Query(c, "SELECT repo_id, json FROM snapshot", r => (r.GetString(0), r.GetString(1))).ToDictionary(x => x.Item1, x => x.Item2));
    public void SaveSnapshot(string repoId, string json) =>
        Write(c => Exec(c, "INSERT INTO snapshot VALUES($r,$j) ON CONFLICT(repo_id) DO UPDATE SET json=excluded.json", ("$r", repoId), ("$j", json)));

    /// <summary>Removes everything that belongs to a repository. Conversations stay, because they can belong to other repositories.</summary>
    /// <param name="commonDirKey">Key of the git folder, for the stored merge tests.</param>
    public void ForgetRepo(string repoId, string? commonDirKey = null) => Write(c =>
    {
        if (commonDirKey is { Length: > 0 }) Exec(c, "DELETE FROM merge_verdict WHERE repo_key>=$k AND repo_key<$e", ("$k", commonDirKey + "|"), ("$e", commonDirKey + "}"));
        foreach (var t in (string[])["snapshot", "ref_item", "activity", "todo_mark", "conversation_repo"]) Exec(c, $"DELETE FROM {t} WHERE repo_id=$r", ("$r", repoId));
    });
}
