using System.Text.Json;
using AgentRepos.Core.Agents;
using AgentRepos.Core.Agents.Cursor;
using AgentRepos.Core.Model;
using AgentRepos.Core.Storage;
using Microsoft.Data.Sqlite;

namespace AgentRepos.Tests.Agents.Cursor;

/// <summary>A synthetic Cursor installation and an empty index.</summary>
public sealed class CursorFixture : IDisposable
{
    public static readonly DateTimeOffset T = new(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);

    // The statements of the real database.
    const string Tables = """
        CREATE TABLE ItemTable (key TEXT UNIQUE ON CONFLICT REPLACE, value BLOB);
        CREATE TABLE cursorDiskKV (key TEXT UNIQUE ON CONFLICT REPLACE, value BLOB);
        """;
    const string HeaderTable = """
        CREATE TABLE composerHeaders (composerId TEXT PRIMARY KEY, workspaceId TEXT, createdAt INTEGER, lastUpdatedAt INTEGER,
          isArchived INTEGER, isSubagent INTEGER, recency INTEGER, checkpointAt INTEGER, value TEXT, subagentTypeName TEXT);
        CREATE INDEX idx_composerHeaders_0 ON composerHeaders (workspaceId, isSubagent, isArchived, recency);
        CREATE INDEX idx_composerHeaders_1 ON composerHeaders (recency, composerId);
        """;

    public TestFolder Dir { get; } = new();
    public IndexStore Index { get; }
    public AgentPaths Paths { get; }
    public string Database => Dir["roaming/Cursor/User/globalStorage/state.vscdb"];
    public bool Running { get; set; }
    public DateTimeOffset Now { get; set; } = T.AddDays(3);
    public CursorSource Source { get; }

    public CursorFixture()
    {
        Index = new(Dir["index.db"]);
        Paths = new(Dir["home"], Dir["roaming"], Dir["local"]);
        Source = NewSource();
    }

    public CursorSource NewSource() => new(Paths) { IsCursorRunning = () => Running, Now = () => Now };

    public void Dispose() { Index.Dispose(); Dir.Dispose(); }

    public Task Sync(IProgress<SyncProgress>? progress = null) => Source.SyncAsync(Index.ForAgent(AgentIds.Cursor), SyncRequest.Everything, progress, TestContext.Current.CancellationToken);
    public Task SyncChanged(params string[] folders) => Source.SyncAsync(Index.ForAgent(AgentIds.Cursor), new(false, folders, []), null, TestContext.Current.CancellationToken);
    public string Storage => Path.GetDirectoryName(Database)!;

    // ---------- database ----------

    public SqliteConnection Open()
    {
        Directory.CreateDirectory(Storage);
        var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString());
        c.Open();
        return c;
    }

    public void CreateDatabase(bool headers = true)
    {
        using var c = Open();
        Run(c, "PRAGMA journal_mode=WAL;" + Tables + (headers ? HeaderTable : ""));
    }

    /// <summary>Writes with a new connection. After it closes, no side file is left, as with a closed Cursor.</summary>
    public void Write(Action<CursorRows> work)
    {
        if (!File.Exists(Database)) CreateDatabase();
        using var c = Open();
        using var tx = c.BeginTransaction();
        work(new(c));
        tx.Commit();
    }

    public static void Run(SqliteConnection c, string sql, params (string, object?)[] args)
    {
        using var k = c.CreateCommand();
        k.CommandText = sql;
        foreach (var (n, v) in args) k.Parameters.AddWithValue(n, v ?? DBNull.Value);
        k.ExecuteNonQuery();
    }

    // ---------- files ----------

    public string Transcript(string slug, string id, string text, string? parent = null) =>
        Dir.Write(parent is null ? $"home/.cursor/projects/{slug}/agent-transcripts/{id}/{id}.jsonl" : $"home/.cursor/projects/{slug}/agent-transcripts/{parent}/subagents/{id}.jsonl", text);

    public void CommandLineChat(string folder, string id, string? meta) =>
        Dir.Write($"home/.cursor/chats/{CursorFiles.Md5(folder).ToLowerInvariant()}/{id}/{(meta is null ? "store.db" : "meta.json")}", meta ?? "not opened");

    public static string Line(string role, params object[] parts) => JsonSerializer.Serialize(new { role, message = new { content = parts } }) + "\n";
    public static object Say(string text) => new { type = "text", text };
    public static object Use(string name, object input) => new { type = "tool_use", name, input };
    public static string Ask(string text, string? time = null) => Line("user", Say((time is null ? "" : $"<timestamp>{time}</timestamp>\n") + $"<user_query>\n{text}\n</user_query>"));

    // ---------- index ----------

    public ConversationRow Chat(string id) => Index.GetConversation(Index.FindConversation(AgentIds.Cursor, id)!.Value)!;
    public IReadOnlyList<ConversationRow> Chats => Index.GetConversations(new(), 0, 1000);
    public IReadOnlyList<MessageRow> Messages(string id, bool tools = true) => Index.GetMessages(Index.FindConversation(AgentIds.Cursor, id)!.Value, tools, 0, 10_000);
    public string[] Texts(string id, bool tools = true) => [.. Messages(id, tools).Select(m => m.Text)];
}

/// <summary>Writes rows in the forms that Cursor uses.</summary>
public sealed class CursorRows(SqliteConnection c)
{
    public SqliteConnection Connection => c;
    static long Ms(DateTimeOffset t) => t.ToUnixTimeMilliseconds();
    static string Json(object o) => o as string ?? JsonSerializer.Serialize(o);

    public void Header(string id, object value, DateTimeOffset? created = null, DateTimeOffset? updated = null, bool archived = false, bool subagent = false)
    {
        long at = Ms(created ?? CursorFixture.T);
        CursorFixture.Run(c, "INSERT OR REPLACE INTO composerHeaders(composerId,createdAt,lastUpdatedAt,isArchived,isSubagent,recency,value) VALUES($i,$c,$u,$a,$s,$r,$v)",
            ("$i", id), ("$c", at), ("$u", updated is { } u ? Ms(u) : null), ("$a", archived ? 1 : 0), ("$s", subagent ? 1 : 0), ("$r", updated is { } w ? Ms(w) : at), ("$v", Json(value)));
    }

    public void Kv(string key, object? value) => CursorFixture.Run(c, "INSERT INTO cursorDiskKV VALUES($k,$v)", ("$k", key), ("$v", value is null ? null : Json(value)));
    public void Item(string key, object value) => CursorFixture.Run(c, "INSERT INTO ItemTable VALUES($k,$v)", ("$k", key), ("$v", Json(value)));
    public void Bubble(string chat, string id, object? value) => Kv($"bubbleId:{chat}:{id}", value);

    /// <summary>The older format: the order is in the chat.</summary>
    public void Order(string chat, params string[] bubbles) => Detail(chat, new { fullConversationHeadersOnly = bubbles.Select(b => new { bubbleId = b, type = 2 }), modelConfig = new { modelName = "default" }, status = "completed", blobEncryptionKey = "never read" });
    public void Detail(string chat, object value) => Kv("composerData:" + chat, value);
    /// <summary>The newer format: numbered parts.</summary>
    public void Part(string chat, int n, params object[] entries) => Kv($"composerConvHeaders:{chat}:{n:000000}", entries.Select(e => e is string s ? new { bubbleId = s, type = 2 } : e).ToArray());

    public static object User(string text, DateTimeOffset? at = null, string? model = null) => new { type = 1, tokenCount = new { inputTokens = 0, outputTokens = 0 }, createdAt = Iso(at), text, modelInfo = new { modelName = model ?? "default" } };
    public static object Says(string text, DateTimeOffset? at = null, long input = 0, long output = 0) => new { type = 2, tokenCount = new { inputTokens = input, outputTokens = output }, createdAt = Iso(at), text };
    public static string? Iso(DateTimeOffset? at) => at?.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

    public static object Tool(string name, object args, object? result = null, DateTimeOffset? at = null, string? status = "completed", string? call = null, object? raw = null, DateTimeOffset? ended = null) => new
    {
        type = 2, createdAt = Iso(at), text = "", capabilityType = 15, completedAtMs = ended?.ToUnixTimeMilliseconds(),
        toolFormerData = new { toolCallId = call ?? Guid.NewGuid().ToString(), status, name, rawArgs = raw is null ? null : Json(raw), tool = 1, @params = Json(args), result = result is null ? null : Json(result) }
    };

    public static object Shell(string command, string? cwd = null, string? output = "", DateTimeOffset? at = null, DateTimeOffset? ended = null, string? call = null) =>
        Tool("run_terminal_command_v2", new { command, cwd = cwd ?? "" }, new { output, rejected = false }, at, ended: ended, call: call);
    public static object Edit(string file, DateTimeOffset? at = null, string status = "completed", string? call = null) => Tool("edit_file_v2", new { relativeWorkspacePath = file, noCodeblock = true }, status == "completed" ? new { afterContentId = "x" } : null, at, status, call);
}
