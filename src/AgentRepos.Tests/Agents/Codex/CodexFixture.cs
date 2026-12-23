using System.IO.Compression;
using System.Text;
using System.Text.Json;
using AgentRepos.Core.Agents;
using AgentRepos.Core.Agents.Codex;
using AgentRepos.Core.Model;
using AgentRepos.Core.Storage;
using Microsoft.Data.Sqlite;

namespace AgentRepos.Tests.Agents.Codex;

/// <summary>A synthetic Codex data folder with both databases in WAL mode, and an index for the result.</summary>
internal sealed class CodexFixture : IDisposable
{
    public const string Guardian = """{"subagent":{"other":"guardian"}}""";
    public static readonly DateTimeOffset T = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    readonly TestFolder _dir = new();
    public TestFolder Dir => _dir;
    public string Home => _dir["user/.codex"];
    public string StateDb { get; }
    public string HistoryDb => Path.Combine(Home, "thread_history_1.sqlite");
    public IndexStore Store { get; }
    public IAgentIndex Index { get; }
    public CodexSource Source { get; }
    public DateTimeOffset Now = T.AddDays(1);

    sealed class Clock(CodexFixture f) : TimeProvider { public override DateTimeOffset GetUtcNow() => f.Now; }

    public CodexFixture(string stateName = "state_5.sqlite", bool history = true)
    {
        Directory.CreateDirectory(Path.Combine(Home, "sessions"));
        StateDb = Path.Combine(Home, stateName);
        Exec(StateDb, """
            PRAGMA journal_mode=WAL;
            CREATE TABLE threads(id TEXT PRIMARY KEY, rollout_path TEXT NOT NULL, created_at INTEGER NOT NULL, updated_at INTEGER NOT NULL, source TEXT NOT NULL, cwd TEXT NOT NULL, title TEXT NOT NULL,
              tokens_used INTEGER NOT NULL DEFAULT 0, archived INTEGER NOT NULL DEFAULT 0, git_sha TEXT, git_branch TEXT, git_origin_url TEXT, first_user_message TEXT NOT NULL DEFAULT '', agent_nickname TEXT,
              model TEXT, agent_path TEXT, created_at_ms INTEGER, updated_at_ms INTEGER, thread_source TEXT, recency_at_ms INTEGER NOT NULL DEFAULT 0, name TEXT);
            CREATE INDEX idx_threads_updated_at_ms ON threads(updated_at_ms DESC, id DESC);
            CREATE TABLE thread_spawn_edges(parent_thread_id TEXT NOT NULL, child_thread_id TEXT NOT NULL PRIMARY KEY, status TEXT NOT NULL);
            CREATE TABLE thread_attachments(id TEXT PRIMARY KEY, thread_id TEXT NOT NULL, attachment_type TEXT NOT NULL, identity_key TEXT NOT NULL, payload TEXT NOT NULL, created_at INTEGER NOT NULL);
            """);
        if (history) Exec(HistoryDb, """
            PRAGMA journal_mode=WAL;
            CREATE TABLE thread_history_projection_state(thread_id TEXT PRIMARY KEY, next_rollout_byte_offset INTEGER NOT NULL, next_rollout_ordinal INTEGER NOT NULL, items_revision TEXT, items_revision_byte_offset INTEGER);
            CREATE TABLE thread_items(thread_id TEXT NOT NULL, turn_id TEXT NOT NULL, item_id TEXT NOT NULL, rollout_ordinal INTEGER NOT NULL, created_at_ms INTEGER NOT NULL, item_json TEXT NOT NULL,
              item_type TEXT NOT NULL DEFAULT '', updated_at_ordinal INTEGER NOT NULL DEFAULT 0, started_at_ms INTEGER, completed_at_ms INTEGER, PRIMARY KEY(thread_id, turn_id, item_id));
            CREATE INDEX idx_thread_items_updated_page ON thread_items(thread_id, updated_at_ordinal);
            CREATE TABLE thread_realtime_items(thread_id TEXT NOT NULL, item_id TEXT NOT NULL, rollout_ordinal INTEGER NOT NULL, created_at_ms INTEGER NOT NULL, item_type TEXT NOT NULL, item_json TEXT NOT NULL, PRIMARY KEY(thread_id, item_id));
            """);
        Store = new(_dir["index.db"]);
        Index = Store.ForAgent(AgentIds.Codex);
        Source = new(Paths, () => true, new Clock(this));
    }

    public AgentPaths Paths => new(_dir["user"], _dir["user/AppData/Roaming"], _dir["user/AppData/Local"]);

    public void Dispose() { Store.Dispose(); _dir.Dispose(); }

    public static string Id(int n) => $"019a0000-0000-7000-8000-{n:x12}";
    public static long Ms(double minutes = 0) => T.AddMinutes(minutes).ToUnixTimeMilliseconds();
    // Codex does not escape quotes and letters.
    static readonly JsonSerializerOptions Plain = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    public static string Json(object o) => JsonSerializer.Serialize(o, Plain);

    // ---------- databases ----------

    /// <summary>Opens for writing, so SQLite removes its side files at the end.</summary>
    public static void Exec(string db, string sql, params object?[] args)
    {
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db, Pooling = false }.ToString());
        c.Open();
        Exec(c, sql, args);
    }

    public static void Exec(SqliteConnection c, string sql, params object?[] args)
    {
        using var k = c.CreateCommand();
        k.CommandText = sql;
        for (int i = 0; i < args.Length; i++) k.Parameters.AddWithValue("$" + (i + 1), args[i] ?? DBNull.Value);
        k.ExecuteNonQuery();
    }

    public string RolloutPath(string id, string? segment = null, double minutes = 0) =>
        Path.Combine(Home, "sessions", "2026", "12", "01", $"rollout-{T.AddMinutes(minutes):yyyy-MM-ddTHH-mm-ss}-{id}{(segment is null ? "" : "_" + segment)}.jsonl");

    public void Thread(string id, string source = "vscode", string? name = null, string title = "", string cwd = @"\\?\D:\src\app", string? branch = null, string? remote = null, long tokens = 0,
        double updated = 0, double? recency = null, bool archived = false, string? nickname = null, string? agentPath = null, string? path = null, string threadSource = "user", string first = "") =>
        Exec(StateDb, """
            INSERT INTO threads(id,rollout_path,created_at,updated_at,source,cwd,title,tokens_used,archived,git_branch,git_origin_url,first_user_message,agent_nickname,model,agent_path,created_at_ms,updated_at_ms,thread_source,recency_at_ms,name)
            VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13,'model-x',$14,$15,$16,$17,$18,$19)
            """, id, path ?? RolloutPath(id), Ms() / 1000, Ms(updated) / 1000, source, cwd, title, tokens, archived ? 1 : 0, branch, remote, first, nickname, agentPath, Ms(), Ms(updated), threadSource, Ms(recency ?? updated), name);

    public void Touch(string id, double updated) => Exec(StateDb, "UPDATE threads SET updated_at_ms=$2, updated_at=$2/1000, recency_at_ms=$2 WHERE id=$1", id, Ms(updated));

    public void Projection(string id, long bytes, long ordinal) =>
        Exec(HistoryDb, "INSERT INTO thread_history_projection_state VALUES($1,$2,$3,$4,$2) ON CONFLICT DO UPDATE SET next_rollout_byte_offset=$2, next_rollout_ordinal=$3, items_revision=$4", id, bytes, ordinal, Guid.NewGuid().ToString("N"));

    /// <summary>Writes items with the ordinals from <paramref name="from"/> on, and the state of the history.</summary>
    public void Items(string id, long from, params object[] items)
    {
        using (var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = HistoryDb, Pooling = false }.ToString()))
        {
            c.Open();
            using var tx = c.BeginTransaction();
            long n = from;
            foreach (var o in items)
            {
                var json = o as string ?? Json(o);
                string type = "agentMessage", item = "item" + n;
                try { using var d = JsonDocument.Parse(json); if (d.RootElement.Text("type") is { } t) type = t; if (d.RootElement.Text("id") is { } i) item = i; } catch (JsonException) { }
                Exec(c, "INSERT OR REPLACE INTO thread_items VALUES($1,'turn1',$2,$3,$4,$5,$6,$3,$4,$7)", id, item, n, Ms(n), json, type, Ms(n) + 2000);
                n++;
            }
            tx.Commit();
        }
        var file = RolloutPath(id);
        Projection(id, File.Exists(file) ? new FileInfo(file).Length : from + items.Length, from + items.Length);
    }

    // ---------- items ----------

    public static object User(string text, string? clientId = null) => new { type = "userMessage", clientId, content = new[] { new { type = "text", text } } };
    public static object Agent(string text) => new { type = "agentMessage", text, phase = "final_answer" };
    public static object Command(string script, string output = "", int exit = 0, string cwd = @"D:\src\app", string? id = null, string? status = null) => new
    {
        type = "commandExecution", id = id ?? "call" + Guid.NewGuid().ToString("N"), command = "\"C:\\Program Files\\PowerShell\\7\\pwsh.exe\" -Command '" + script + "'", cwd, source = "unifiedExecStartup",
        status = status ?? (exit == 0 ? "completed" : "failed"), commandActions = new[] { new { type = "unknown", command = script } }, aggregatedOutput = output, exitCode = status == "inProgress" ? (int?)null : exit
    };
    public static object Edit(string path, string status = "completed", string? move = null) =>
        new { type = "fileChange", changes = new[] { new { path, kind = new { type = "update", move_path = move }, diff = "a diff that is not stored" } }, status };

    // ---------- rollout files ----------

    public static string Line(string type, object payload, double minutes = 0) => Json(new { timestamp = T.AddMinutes(minutes).ToString("yyyy-MM-ddTHH:mm:ss.fffZ"), ordinal = 1, type, payload });
    public static string Meta(string id, string? branch = "main", object? historyBase = null, string mode = "paginated", string? parent = null) =>
        Line("session_meta", new { id, cwd = @"D:\src\app", history_mode = mode, git = new { branch }, history_base = historyBase, parent_thread_id = parent, base_instructions = new { text = new string('x', 5000) } });
    public static object Usage(long input, long cached, long output) => new { input_tokens = input, cached_input_tokens = cached, output_tokens = output, reasoning_output_tokens = 1, total_tokens = input + output };
    public static string Tokens(object total, object last, double minutes = 0, object? limits = null) =>
        Line("event_msg", new { type = "token_count", info = new { total_token_usage = total, last_token_usage = last }, rate_limits = limits }, minutes);

    public static void Append(string path, params string[] lines)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.AppendAllText(path, string.Concat(lines.Select(l => l + "\n")), new UTF8Encoding(false));
    }

    /// <summary>What Codex does with a file that was not used for a week. The time of the file stays.</summary>
    public static void Compress(string path)
    {
        var time = File.GetLastWriteTimeUtc(path);
        using (var target = new ZstandardStream(File.Create(path + ".zst"), CompressionMode.Compress)) target.Write(File.ReadAllBytes(path));
        File.SetLastWriteTimeUtc(path + ".zst", time);
        File.Delete(path);
    }

    // ---------- result ----------

    public Task Sync(bool full = true) =>
        Source.SyncAsync(Index, full ? SyncRequest.Everything : new(false, [Path.Combine(Home, "sessions", "2026", "12", "01")], []), null, TestContext.Current.CancellationToken);

    public long Conversation(string id) => Store.FindConversation(AgentIds.Codex, id) ?? 0;
    public ConversationRow Row(string id) => Store.GetConversation(Conversation(id))!;
    public List<(MessageRole Role, string Text)> Messages(string id) => [.. Store.GetMessages(Conversation(id), true, 0, 1000).Select(m => (m.Role, m.Text))];

    /// <summary>All rows of a query on the index, as text.</summary>
    public List<string> Query(string sql, string db = "index.db")
    {
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _dir[db], Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        c.Open();
        using var k = c.CreateCommand();
        k.CommandText = sql;
        using var r = k.ExecuteReader();
        var l = new List<string>();
        while (r.Read()) l.Add(string.Join('|', Enumerable.Range(0, r.FieldCount).Select(i => r.IsDBNull(i) ? "" : Convert.ToString(r.GetValue(i), System.Globalization.CultureInfo.InvariantCulture))));
        return l;
    }

    /// <summary>Everything that depends on the source, without the internal ids of the index.</summary>
    public string Dump(string db = "index.db") => string.Join('\n', ((string[])[
        "SELECT source_id, kind, title, folder, branch, last_ms, tokens, user_count, assistant_count, note FROM conversation ORDER BY 1",
        "SELECT c.source_id, m.seq, m.role, m.at_ms, m.text FROM message m JOIN conversation c ON c.id=m.conversation_id ORDER BY 1, 2, 3, 5",
        "SELECT c.source_id, p.use, p.path_key, p.count, p.first_ms, p.last_ms FROM path_use p JOIN conversation c ON c.id=p.conversation_id ORDER BY 1, 2, 3",
        "SELECT c.source_id, g.verb, g.branch, g.started_ms, g.confirmed, g.ended_ms, g.succeeded, g.folder_key, g.path_key FROM git_action g JOIN conversation c ON c.id=g.conversation_id ORDER BY 1, 4, 2, 3",
        "SELECT c.source_id, k.sha, k.branch, k.folder_key, k.at_ms FROM commit_claim k JOIN conversation c ON c.id=k.conversation_id ORDER BY 1, 2",
        "SELECT c.source_id, u.input, u.cache_read, u.output, u.at_ms FROM usage u JOIN conversation c ON c.id=u.conversation_id ORDER BY 1, 5"]).SelectMany(q => Query(q, db)));
}
