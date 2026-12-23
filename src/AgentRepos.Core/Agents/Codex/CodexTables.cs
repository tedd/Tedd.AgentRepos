using System.Text.Json;
using AgentRepos.Core.Model;
using AgentRepos.Core.Storage;
using Microsoft.Data.Sqlite;

namespace AgentRepos.Core.Agents.Codex;

internal enum ThreadKind { Main, Spawned, Review }

/// <param name="Storage">Id under which the newest items are stored: the thread id, or a segment id when the thread was split.</param>
/// <param name="RolloutPath">Without the "\\?\" prefix and without ".zst".</param>
internal sealed record ThreadRow(string Id, string Storage, string RolloutPath, ThreadKind Kind, string? Parent, string? Title, string Folder, string? Branch, string? RemoteUrl,
    string? Model, long Tokens, long CreatedMs, long UpdatedMs, long RecencyMs, bool Archived)
{
    public bool IsSplit => Storage != Id;

    /// <summary>Changes when a value changes that the index shows.</summary>
    public string Fingerprint { get; } = IndexStore.Hash(string.Join('\n', RolloutPath, Parent, Title, Folder, Branch, RemoteUrl, Model, CreatedMs, RecencyMs, Archived)).ToString("x");
}

/// <summary>How far Codex has copied a rollout file to the history database.</summary>
internal readonly record struct Projection(long Bytes, long Ordinal, string Revision);

/// <summary>Reads state_N.sqlite and the small tables of thread_history_N.sqlite.</summary>
internal static class CodexTables
{
    /// <summary>Automatic approval reviews. They are more than half of all threads and no conversations. "thread_source" does not mark all of them.</summary>
    const string NotGuardian = "source NOT LIKE '{%\"guardian\"%'";

    /// <summary>The files with the newest changes, of any kind of thread. A review can have the newest rate limits too.</summary>
    public static List<string> NewestRollouts(SqliteConnection db, int count)
    {
        var cols = Columns(db, "threads");
        var l = new List<string>();
        if (!cols.Contains("rollout_path")) return l;
        using var k = db.CreateCommand();
        k.CommandText = $"SELECT rollout_path FROM threads ORDER BY {(cols.Contains("updated_at_ms") ? "updated_at_ms" : "updated_at")} DESC LIMIT $n";
        k.Parameters.AddWithValue("$n", count);
        using var r = k.ExecuteReader();
        while (r.Read()) l.Add(PlainPath(r.GetString(0)));
        return l;
    }

    static HashSet<string> Columns(SqliteConnection db, string table)
    {
        using var k = db.CreateCommand();
        k.CommandText = "SELECT name FROM pragma_table_info($t)";
        k.Parameters.AddWithValue("$t", table);
        using var r = k.ExecuteReader();
        var s = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (r.Read()) s.Add(r.GetString(0));
        return s;
    }

    /// <param name="since">Only threads that changed at or after this time (updated_at_ms), or null for all.</param>
    /// <returns>The threads, and the time of the newest change of any thread.</returns>
    public static (List<ThreadRow> Rows, long Newest) ReadThreads(SqliteConnection db, long? since)
    {
        var cols = Columns(db, "threads");
        if (!cols.Contains("id") || !cols.Contains("rollout_path") || !cols.Contains("source")) return ([], 0);
        string updated = cols.Contains("updated_at_ms") ? "updated_at_ms" : "updated_at*1000";
        using var k = db.CreateCommand();
        k.CommandText = $"SELECT max({updated}) FROM threads";
        long newest = k.ExecuteScalar() is long n ? n : 0;
        return (Select(db, cols, since is null ? NotGuardian : $"{updated}>=$s AND {NotGuardian}", since is { } s ? [("$s", s)] : []), newest);
    }

    public static List<ThreadRow> ReadThreads(SqliteConnection db, IReadOnlyCollection<string> ids)
    {
        var cols = Columns(db, "threads");
        var l = new List<ThreadRow>();
        foreach (var part in ids.Chunk(400))
            l.AddRange(Select(db, cols, $"id IN ({string.Join(',', part.Select((_, i) => "$i" + i))}) AND {NotGuardian}", [.. part.Select((x, i) => ("$i" + i, (object)x))]));
        return l;
    }

    static List<ThreadRow> Select(SqliteConnection db, HashSet<string> cols, string where, (string, object)[] args)
    {
        string Col(string name, string fallback = "NULL") => cols.Contains(name) ? "t." + name : fallback;
        string parent = ForeignDb.HasTable(db, "thread_spawn_edges") ? "(SELECT parent_thread_id FROM thread_spawn_edges e WHERE e.child_thread_id=t.id)" : "NULL";
        using var k = db.CreateCommand();
        // A title is often the whole first message with up to 30,000 characters. Its start is enough, but it can begin with context that is removed.
        k.CommandText = $"""
            SELECT t.id, t.rollout_path, t.source, {parent}, {Col("name")}, substr({Col("title")},1,4000), CASE WHEN {Col("title", "''")}='' THEN substr({Col("first_user_message")},1,4000) END,
              {Col("cwd")}, {Col("git_branch")}, {Col("git_origin_url")}, {Col("model")}, {Col("tokens_used", "0")}, {Col("archived", "0")}, {Col("agent_nickname")}, {Col("agent_path")},
              coalesce({Col("created_at_ms")}, {Col("created_at", "0")}*1000), coalesce({Col("updated_at_ms")}, {Col("updated_at", "0")}*1000), nullif({Col("recency_at_ms")},0)
            FROM threads t WHERE {where}
            """;
        foreach (var (name, value) in args) k.Parameters.AddWithValue(name, value);
        using var r = k.ExecuteReader();
        var l = new List<ThreadRow>();
        while (r.Read())
        {
            string? S(int i) => r.IsDBNull(i) ? null : r.GetString(i);
            long N(int i) => r.IsDBNull(i) ? 0 : r.GetInt64(i);
            var (kind, sourceParent) = Classify(S(2) ?? "");
            string id = r.GetString(0), path = PlainPath(S(1));
            // The title of a subagent with inherited history is the title of its parent. Its nickname and task name tell more.
            var title = kind switch
            {
                ThreadKind.Spawned => SubagentTitle(S(13), S(14)) ?? CodexText.FirstLine(S(4)),
                ThreadKind.Review => "Code review",
                _ => CodexText.FirstLine(S(4)) ?? CodexText.FirstLine(CodexText.Parse(S(5) ?? "").User) ?? CodexText.FirstLine(CodexText.Parse(S(6) ?? "").User)
            };
            l.Add(new(id, StorageId(path, id), path, kind, S(3) ?? sourceParent, title, PathNorm.Native(S(7)), S(8), CodexText.WithoutLogin(S(9)), S(10), N(11),
                N(15), N(16), r.IsDBNull(17) ? N(16) : N(17), N(12) != 0));
        }
        return l;
    }

    static string? SubagentTitle(string? nickname, string? path)
    {
        var task = path?.Split('/')[^1];
        return (string.IsNullOrWhiteSpace(nickname), string.IsNullOrWhiteSpace(task)) switch { (false, false) => nickname + ": " + task, (false, true) => nickname, (true, false) => task, _ => null };
    }

    /// <summary>The kind comes from "source": a word, or an object for everything that Codex started by itself.</summary>
    internal static (ThreadKind Kind, string? Parent) Classify(string source)
    {
        if (!source.StartsWith('{')) return (ThreadKind.Main, null);
        try
        {
            using var d = JsonDocument.Parse(source);
            var sub = d.RootElement.Get("subagent");
            if (sub.ValueKind == JsonValueKind.Undefined) return (ThreadKind.Main, null);
            var spawn = sub.Get("thread_spawn");
            return spawn.ValueKind == JsonValueKind.Object ? (ThreadKind.Spawned, spawn.Text("parent_thread_id")) : (ThreadKind.Review, null);
        }
        catch (JsonException) { return (ThreadKind.Main, null); }
    }

    static string PlainPath(string? path)
    {
        var p = PathNorm.Native(path);
        return p.EndsWith(".zst", StringComparison.OrdinalIgnoreCase) ? p[..^4] : p;
    }

    /// <summary>"rollout-(time)-(thread id)_(segment id).jsonl" keeps its items under the segment id.</summary>
    internal static string StorageId(string rolloutPath, string threadId)
    {
        var n = Path.GetFileNameWithoutExtension(rolloutPath);
        int at = n.LastIndexOf(threadId + "_", StringComparison.OrdinalIgnoreCase);
        return at < 0 || at + threadId.Length + 1 >= n.Length ? threadId : n[(at + threadId.Length + 1)..];
    }

    public static Dictionary<string, Projection> ReadProjections(SqliteConnection db)
    {
        var d = new Dictionary<string, Projection>();
        if (!ForeignDb.HasTable(db, "thread_history_projection_state") || !ForeignDb.HasTable(db, "thread_items")) return d;
        using var k = db.CreateCommand();
        k.CommandText = $"SELECT thread_id, next_rollout_byte_offset, next_rollout_ordinal, {(Columns(db, "thread_history_projection_state").Contains("items_revision") ? "items_revision" : "NULL")} FROM thread_history_projection_state";
        using var r = k.ExecuteReader();
        while (r.Read()) d[r.GetString(0)] = new(r.GetInt64(1), r.GetInt64(2), r.IsDBNull(3) ? "" : r.GetString(3));
        return d;
    }

    /// <summary>Threads with a voice transcript.</summary>
    public static HashSet<string> ReadVoiceThreads(SqliteConnection db)
    {
        var s = new HashSet<string>();
        if (!ForeignDb.HasTable(db, "thread_realtime_items")) return s;
        using var k = db.CreateCommand();
        k.CommandText = "SELECT DISTINCT thread_id FROM thread_realtime_items WHERE item_type='transcript_segment'";
        using var r = k.ExecuteReader();
        while (r.Read()) s.Add(r.GetString(0));
        return s;
    }

    /// <summary>Worktrees and pull requests that Codex has attached to threads. Other attachments hold screenshots and are not selected.</summary>
    public static (List<AgentWorktree> Worktrees, List<PullRequestLink> PullRequests) ReadAttachments(SqliteConnection db)
    {
        var worktrees = new Dictionary<string, AgentWorktree>();
        var pulls = new List<PullRequestLink>();
        if (!ForeignDb.HasTable(db, "thread_attachments")) return ([], pulls);
        using var k = db.CreateCommand();
        k.CommandText = "SELECT thread_id, attachment_type, payload, created_at FROM thread_attachments WHERE attachment_type IN ('worktree','archived_worktree','pull_request') ORDER BY created_at, id";
        using var r = k.ExecuteReader();
        while (r.Read())
            try
            {
                string thread = r.GetString(0), type = r.GetString(1);
                var at = CodexSink.Time(r.GetInt64(3) * 1000);
                using var d = JsonDocument.Parse(r.GetString(2));
                var o = d.RootElement;
                if (type == "pull_request")
                {
                    if (PullRequest(o.Text("url")) is { } pr) pulls.Add(new(thread, pr.Url, pr.Number, pr.Repository, o.Text("headBranch"), null, at));
                    continue;
                }
                var w = o.Get("worktree") is { ValueKind: JsonValueKind.Object } inner ? inner : o;
                if (PathNorm.Key(w.Text("root")) is not { Length: > 0 } key) continue;
                var repo = o.Get("recovery").Text("repository") ?? w.Text("sourceGitRoot") ?? w.Text("sourceCwd");
                // Many threads can point to one worktree. The first one made it. The time of an archive entry is not the time of the creation.
                bool archived = type != "worktree";
                if (!worktrees.TryGetValue(key, out var known) || known.CreatedAt is null && !archived)
                    worktrees[key] = new(w.Text("root")!, null, null, repo ?? known?.RepoPath, archived ? null : at, thread, Registry);
                else if (known.RepoPath is null && repo is not null) worktrees[key] = known with { RepoPath = repo };
            }
            catch (JsonException) { }
            catch (InvalidCastException) { }
        return ([.. worktrees.Values], pulls);
    }

    public const string Registry = "the worktree list of Codex";

    internal static (string Url, int Number, string? Repository)? PullRequest(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return null;
        var s = u.AbsolutePath.Trim('/').Split('/');
        int at = Array.FindIndex(s, x => x is "pull" or "pulls" or "merge_requests" or "pullrequest" or "pull-requests");
        return at > 0 && at + 1 < s.Length && int.TryParse(s[at + 1], out int n) ? (CodexText.WithoutLogin(url)!, n, string.Join('/', s[..at].Where(x => x != "-"))) : null;
    }
}
