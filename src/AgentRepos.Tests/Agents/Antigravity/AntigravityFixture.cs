using System.Text;
using AgentRepos.Core.Agents;
using AgentRepos.Core.Agents.Antigravity;
using AgentRepos.Core.Model;
using AgentRepos.Core.Storage;
using Microsoft.Data.Sqlite;

namespace AgentRepos.Tests.Agents.Antigravity;

/// <summary>Writes a protobuf message.</summary>
sealed class PbWriter
{
    readonly MemoryStream _s = new();

    void Varint(ulong v) { for (; v > 127; v >>= 7) _s.WriteByte((byte)(v | 128)); _s.WriteByte((byte)v); }
    public PbWriter Num(int field, long v) { Varint((ulong)field << 3); Varint((ulong)v); return this; }
    public PbWriter Bytes(int field, ReadOnlySpan<byte> b) { Varint((ulong)field << 3 | 2); Varint((ulong)b.Length); _s.Write(b); return this; }
    public PbWriter Text(int field, string? s) => s is null ? this : Bytes(field, Encoding.UTF8.GetBytes(s));
    public PbWriter Msg(int field, PbWriter? m) => m is null ? this : Bytes(field, m.ToArray());
    public PbWriter Time(int field, DateTimeOffset? t) => t is { } x ? Msg(field, new PbWriter().Num(1, x.ToUnixTimeSeconds()).Num(2, x.Millisecond * 1_000_000L)) : this;
    public byte[] ToArray() => _s.ToArray();
}

/// <summary>A synthetic home folder with the data of Antigravity.</summary>
sealed class AntigravityFixture : IDisposable
{
    public const string App = "antigravity", Cli = "antigravity-cli", Ide = "antigravity-ide";
    public static readonly DateTimeOffset T0 = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    public TestFolder Dir { get; } = new();
    public IndexStore Store { get; }
    public IAgentIndex Index { get; }
    public AntigravitySource Source { get; private set; }
    public AgentPaths Paths { get; }

    public AntigravityFixture()
    {
        Paths = new(Dir["home"], Dir["home/AppData/Roaming"], Dir["home/AppData/Local"]);
        Store = new(Dir["index.db"]);
        Index = Store.ForAgent(AgentIds.Antigravity);
        Source = new(Paths);
    }

    public void Dispose() { Store.Dispose(); Dir.Dispose(); }

    public static string Id(int n) => $"00000000-0000-4000-8000-{n:d12}";
    public string Home(string store) => Dir["home/.gemini/" + store];
    public string DbPath(string id, string store = App) => Path.Combine(Home(store), "conversations", id + ".db");

    /// <summary>As after a restart of the app: nothing is in memory.</summary>
    public void Restart() => Source = new(Paths);

    public void Sync(SyncRequest? request = null) => Source.SyncAsync(Index, request ?? SyncRequest.Everything, null, TestContext.Current.CancellationToken).GetAwaiter().GetResult();

    public ConversationRow Row(string id) => Store.GetConversation(Store.FindConversation(AgentIds.Antigravity, id) ?? throw new InvalidOperationException("Not imported: " + id))!;
    public IReadOnlyList<MessageRow> Messages(string id) => Store.GetMessages(Row(id).Id, true, 0, 100_000);
    public string[] Texts(string id) => [.. Messages(id).Select(m => m.Text)];

    /// <summary>Runs SQL on a database in WAL mode. Closing it removes the side files, as when Antigravity ends.</summary>
    public static void Sql(string path, Action<SqliteConnection> work)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        c.Open();
        Exec(c, "PRAGMA journal_mode=WAL");
        using var tx = c.BeginTransaction();
        work(c);
        tx.Commit();
    }

    public static void Exec(SqliteConnection c, string sql, params object?[] args)
    {
        using var k = c.CreateCommand();
        k.CommandText = sql;
        for (int i = 0; i < args.Length; i++) k.Parameters.AddWithValue("$" + (i + 1), args[i] ?? DBNull.Value);
        k.ExecuteNonQuery();
    }

    public ConversationDb Conversation(string id, string store = App, string trajectory = "t1") => new(DbPath(id, store), id, trajectory);

    public string Encrypted(string id, string store = App) => Dir.Write($"home/.gemini/{store}/conversations/{id}.pb", "no readable content");

    public void Transcript(string id, string name, string store, params string[] lines) =>
        Dir.Write($"home/.gemini/{store}/brain/{id}/.system_generated/logs/{name}", string.Join('\n', lines));

    // ---------- summaries ----------

    public static PbWriter Workspace(string folder, string? root = null, string? branch = null, string? url = null) =>
        new PbWriter().Text(1, folder).Text(2, root).Msg(3, url is null ? null : new PbWriter().Text(1, "app").Text(2, url)).Text(4, branch);

    public void Summary(string id, string title = "", string store = App, PbWriter? raw = null, DateTimeOffset? modified = null, string workspaces = "", string status = "CASCADE_RUN_STATUS_IDLE",
        bool active = false, string agent = "", string parent = "", int depth = 0, string preview = "", string? modifiedText = null) => Sql(Path.Combine(Home(store), "conversation_summaries.db"), c =>
    {
        Exec(c, """
            CREATE TABLE IF NOT EXISTS conversation_summaries(conversation_id text, title text NOT NULL DEFAULT "", preview text NOT NULL DEFAULT "", step_count integer NOT NULL DEFAULT 0,
              last_modified_time datetime NOT NULL, workspace_uris text NOT NULL, status text NOT NULL DEFAULT "", agent_name text NOT NULL DEFAULT "", parent_conversation_id text NOT NULL DEFAULT "",
              nesting_depth integer NOT NULL DEFAULT 0, not_fully_idle numeric NOT NULL DEFAULT false, killed numeric NOT NULL DEFAULT false, app_data_dir text NOT NULL DEFAULT "", raw_summary blob, PRIMARY KEY(conversation_id))
            """);
        Exec(c, "INSERT OR REPLACE INTO conversation_summaries VALUES($1,$2,$3,0,$4,$5,$6,$7,$8,$9,$10,0,$11,$12)", id, title, preview,
            modifiedText ?? (modified ?? T0).UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture) + "+00:00", workspaces, status, agent, parent, depth, active ? 1 : 0, store, raw?.ToArray());
    });

    /// <summary>One row of the search index. Every message starts at a byte offset of the body.</summary>
    public void SearchText(string id, string store, (int Step, string Text)[] user, (int Step, string Text)[] agent) => Sql(Path.Combine(Home(store), "conversation_summaries.db"), c =>
    {
        Exec(c, """
            CREATE VIRTUAL TABLE IF NOT EXISTS conversations_fts USING fts5(conversation_id UNINDEXED, chunk_index UNINDEXED, user_step_byte_offsets UNINDEXED, agent_step_byte_offsets UNINDEXED,
              title, user_body, agent_body, tokenize = 'unicode61 remove_diacritics 2', prefix = '1 2 3')
            """);
        static (string Offsets, string Body) Join((int Step, string Text)[] l)
        {
            var body = new StringBuilder();
            var offsets = new List<string>();
            foreach (var (step, text) in l) { offsets.Add($"[{step},{Encoding.UTF8.GetByteCount(body.ToString())}]"); body.Append(text).Append('\n'); }
            return ("[" + string.Join(',', offsets) + "]", body.ToString());
        }
        var (u, a) = (Join(user), Join(agent));
        Exec(c, "INSERT INTO conversations_fts VALUES($1,-1,NULL,NULL,'title row','','')", id);
        Exec(c, "INSERT INTO conversations_fts VALUES($1,0,$2,$3,'title row',$4,$5)", id, u.Offsets, a.Offsets, u.Body, a.Body);
    });
}

/// <summary>Writes the database of one conversation.</summary>
sealed class ConversationDb
{
    public const int Done = 3, Running = 2, Cleared = 5, Failed = 7;
    readonly string _path;

    public ConversationDb(string path, string id, string trajectory)
    {
        _path = path;
        AntigravityFixture.Sql(path, c =>
        {
            AntigravityFixture.Exec(c, """
                CREATE TABLE IF NOT EXISTS steps(idx INTEGER PRIMARY KEY, step_type INTEGER, status INTEGER, has_subtrajectory INTEGER, metadata BLOB, error_details BLOB, permissions BLOB, task_details BLOB, render_info BLOB, step_payload BLOB, step_format INTEGER);
                CREATE TABLE IF NOT EXISTS trajectory_meta(trajectory_id TEXT PRIMARY KEY, cascade_id TEXT, trajectory_type INTEGER, source INTEGER);
                CREATE TABLE IF NOT EXISTS trajectory_metadata_blob(id TEXT PRIMARY KEY, data BLOB);
                CREATE TABLE IF NOT EXISTS gen_metadata(idx INTEGER PRIMARY KEY, data BLOB, size INTEGER NOT NULL DEFAULT 0);
                DELETE FROM trajectory_meta;
                """);
            AntigravityFixture.Exec(c, "INSERT INTO trajectory_meta VALUES($1,$2,4,1)", trajectory, id);
        });
    }

    public static DateTimeOffset At(int step) => AntigravityFixture.T0.AddSeconds(step);

    public ConversationDb Raw(int idx, int type, int status, byte[]? metadata, byte[]? payload)
    {
        AntigravityFixture.Sql(_path, c => AntigravityFixture.Exec(c, "INSERT OR REPLACE INTO steps(idx, step_type, status, metadata, step_payload) VALUES($1,$2,$3,$4,$5)", idx, type, status, metadata, payload));
        return this;
    }

    public ConversationDb Sql(string sql, params object?[] args) { AntigravityFixture.Sql(_path, c => AntigravityFixture.Exec(c, sql, args)); return this; }

    static PbWriter Meta(int idx) => new PbWriter().Time(1, At(idx)).Num(3, 2).Time(8, At(idx).AddMilliseconds(500)).Time(32, At(idx));

    public static PbWriter Tokens(long input, long read, long output, int model = 1533, string? call = null) =>
        new PbWriter().Num(1, model).Num(2, input).Num(3, output).Num(5, read).Num(9, output / 2).Num(10, output - output / 2).Text(11, call);

    public ConversationDb User(int idx, string text) => Raw(idx, 14, Done, Meta(idx).ToArray(), new PbWriter().Msg(19, new PbWriter().Text(2, text).Msg(3, new PbWriter().Text(1, text)).Msg(12, new PbWriter().Text(1, "settings text"))).ToArray());

    public ConversationDb Assistant(int idx, string? text, PbWriter? tokens = null, int status = Done) =>
        Raw(idx, 15, status, Meta(idx).Msg(9, tokens).ToArray(), new PbWriter().Msg(20, new PbWriter().Text(1, text).Text(3, "hidden thinking").Msg(7, new PbWriter().Text(1, "c1").Text(2, "run_command"))).ToArray());

    public ConversationDb Tool(int idx, string name, string? args, string output = "", int status = Done, string? outputFile = null) => Raw(idx, 132, status,
        Meta(idx).Msg(4, new PbWriter().Text(1, "c" + idx).Text(2, name).Text(3, args)).ToArray(),
        new PbWriter().Msg(140, new PbWriter().Msg(2, new PbWriter().Text(1, output).Text(7, outputFile))).ToArray());

    public ConversationDb Run(int idx, string command, string output = "Command exited with code 0.\n", int status = Done, string? cwd = null, string? outputFile = null) =>
        Tool(idx, "run_command", System.Text.Json.JsonSerializer.Serialize(cwd is null ? new Dictionary<string, object> { ["CommandLine"] = command, ["WaitMsBeforeAsync"] = 500 } : new() { ["Cwd"] = cwd, ["CommandLine"] = command }), output, status, outputFile);

    public ConversationDb Error(int idx, string text) => Raw(idx, 17, Done, Meta(idx).ToArray(), new PbWriter().Msg(24, new PbWriter().Msg(3, new PbWriter().Text(1, text))).ToArray());

    /// <summary>What is left of a step when Antigravity emptied it.</summary>
    public ConversationDb ClearTool(int idx, string name) => Raw(idx, 132, Cleared, Meta(idx).Msg(4, new PbWriter().Text(1, "c" + idx).Text(2, name)).ToArray(), []);
}
