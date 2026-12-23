using System.Text;
using System.Text.Json;
using AgentRepos.Core.Git;
using AgentRepos.Core.Model;
using AgentRepos.Core.Monitoring;
using AgentRepos.Core.Tracking;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace AgentRepos.Core.Storage;

public sealed record TokenSum(long Input, long CacheWrite, long CacheRead, long Output)
{
    public static readonly TokenSum Zero = new(0, 0, 0, 0);
    public bool IsZero => Input == 0 && CacheWrite == 0 && CacheRead == 0 && Output == 0;
    public long Total => Input + CacheWrite + CacheRead + Output;
}

/// <param name="Conversations">Main conversations with at least one message or a note.</param>
/// <param name="TokensNotRecorded">Conversations for which the agent did not store token counts.</param>
public sealed record AgentTotals(string Agent, int Conversations, int Subagents, int ActiveLast7Days, DateTimeOffset? LastActive,
    TokenSum Tokens, TokenSum TokensLast7Days, int TokensNotRecorded, IReadOnlyList<QuotaReading> Quota);

public sealed record ConversationRow(long Id, string Agent, string SourceId, string? Title, string? Model, string? Folder, string? Branch,
    DateTimeOffset? StartedAt, DateTimeOffset? LastActiveAt, int UserMessages, int AssistantMessages, int Subagents, TokenSum Tokens, TokenCoverage Coverage, bool Archived, string? Note, string? SourcePath);

public sealed record MessageRow(long Id, long Seq, MessageRole Role, DateTimeOffset? At, string Text);

/// <param name="Snippet">Text around the hit. A hit starts with <see cref="HitStart"/> and ends with <see cref="HitEnd"/>.</param>
public sealed record SearchHit(long MessageId, long ConversationId, string Agent, string? Title, MessageRole Role, DateTimeOffset? At, string Snippet)
{
    public const char HitStart = (char)2, HitEnd = (char)3;
}

public sealed record ConversationFilter(string? RepoId = null, IReadOnlyCollection<string>? Agents = null, bool IncludeArchived = true);

/// <summary>Folders of one repository: main checkout, current and former worktrees.</summary>
public sealed record RepoRoots(string RepoId, IReadOnlyCollection<string> FolderKeys, string? RemoteUrl);

public sealed record RefMemory(string ItemKey, DateTimeOffset? CreatedAt, DateSource Source, DateTimeOffset FirstSeen, string? LastTip, string? PathKey, DateTimeOffset? GoneAt);

public sealed partial class IndexStore : IMergeCache, IMonitorState
{
    const string Visible = "c.kind=0 AND c.id=c.root_id AND (c.user_count+c.assistant_count>0 OR c.note IS NOT NULL)";

    // ---------- agents ----------

    public IReadOnlyList<AgentTotals> GetAgentTotals(DateTimeOffset now) => Read(c =>
    {
        long week = Ms(now.AddDays(-7))!.Value;
        var conv = Query(c, $"""
            SELECT c.agent, sum({Visible}), sum(c.kind=1), sum({Visible} AND c.last_ms>$w), max(CASE WHEN c.kind=0 THEN c.last_ms END), sum({Visible} AND c.tokens={(int)TokenCoverage.NotRecorded})
            FROM conversation c GROUP BY c.agent
            """, r => (Agent: r.GetString(0), N: r.GetInt32(1), Sub: r.GetInt32(2), Week: r.IsDBNull(3) ? 0 : r.GetInt32(3), Last: Time(r, 4), No: r.GetInt32(5)), ("$w", week)).ToDictionary(x => x.Agent);
        var tok = Query(c, """
            SELECT agent, sum(input), sum(cache_write), sum(cache_read), sum(output),
              sum(iif(hour>=$w,input,0)), sum(iif(hour>=$w,cache_write,0)), sum(iif(hour>=$w,cache_read,0)), sum(iif(hour>=$w,output,0)) FROM usage_hour GROUP BY agent
            """, r => (Agent: r.GetString(0), All: new TokenSum(r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4)), Week: new TokenSum(r.GetInt64(5), r.GetInt64(6), r.GetInt64(7), r.GetInt64(8))), ("$w", week / 3600000)).ToDictionary(x => x.Agent);
        var quota = Query(c, "SELECT agent, window, label, used, resets_ms, estimated, reached, as_of_ms, note FROM quota ORDER BY window",
            r => (Agent: r.GetString(0), Q: new QuotaReading(r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetDouble(3), Time(r, 4), r.GetInt32(5) != 0, r.GetInt32(6) != 0, Time(r, 7)!.Value, Str(r, 8)))).ToLookup(x => x.Agent, x => x.Q);
        return conv.Keys.Union(tok.Keys).Union(quota.Select(q => q.Key)).Select(a =>
        {
            conv.TryGetValue(a, out var v); var t = tok.TryGetValue(a, out var tv) ? tv : (Agent: a, All: TokenSum.Zero, Week: TokenSum.Zero);
            return new AgentTotals(a, v.N, v.Sub, v.Week, v.Last, t.All, t.Week, v.No, quota[a].ToList());
        }).ToList();
    });

    /// <summary>Repository id to conversations per agent.</summary>
    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, (int Count, DateTimeOffset? Last)>> GetRepoConversationCounts() => Read(c =>
        Query(c, $"SELECT x.repo_id, c.agent, count(*), max(c.last_ms) FROM conversation_repo x JOIN conversation c ON c.id=x.conversation_id WHERE {Visible} GROUP BY x.repo_id, c.agent",
            r => (Repo: r.GetString(0), Agent: r.GetString(1), N: r.GetInt32(2), Last: Time(r, 3)))
        .GroupBy(x => x.Repo).ToDictionary(g => g.Key, g => (IReadOnlyDictionary<string, (int, DateTimeOffset?)>)g.ToDictionary(x => x.Agent, x => (x.N, x.Last))));

    // ---------- conversations ----------

    const string RowSelect = """
        SELECT c.id, c.agent, c.source_id, c.title, c.model, c.folder, c.branch, c.started_ms, c.last_ms, c.user_count, c.assistant_count,
          (SELECT count(*) FROM conversation s WHERE s.root_id=c.id AND s.id<>c.id), c.tokens, c.archived, c.note, c.source_path FROM conversation c
        """;

    static ConversationRow MapRow(SqliteDataReader r) => new(r.GetInt64(0), r.GetString(1), r.GetString(2), Str(r, 3), Str(r, 4), Str(r, 5), Str(r, 6), Time(r, 7), Time(r, 8),
        r.GetInt32(9), r.GetInt32(10), r.GetInt32(11), TokenSum.Zero, (TokenCoverage)r.GetInt32(12), r.GetInt32(13) != 0, Str(r, 14), Str(r, 15));

    static string FilterSql(ConversationFilter f, List<(string, object?)> args)
    {
        var sb = new StringBuilder(Visible);
        if (f.RepoId is not null) { sb.Append(" AND c.id IN (SELECT conversation_id FROM conversation_repo WHERE repo_id=$repo)"); args.Add(("$repo", f.RepoId)); }
        if (f.Agents is not null)
        {
            var names = f.Agents.Select((a, i) => { args.Add(("$ag" + i, a)); return "$ag" + i; }).ToList();
            sb.Append(" AND c.agent IN (").Append(string.Join(',', names)).Append(')');
        }
        if (!f.IncludeArchived) sb.Append(" AND c.archived=0");
        return sb.ToString();
    }

    /// <summary>Newest first. <paramref name="titleContains"/> filters on the title.</summary>
    public IReadOnlyList<ConversationRow> GetConversations(ConversationFilter filter, int offset, int count, string? titleContains = null) => Read(c =>
    {
        var args = new List<(string, object?)> { ("$n", count), ("$o", offset) };
        var sql = RowSelect + " WHERE " + FilterSql(filter, args);
        if (!string.IsNullOrWhiteSpace(titleContains)) { sql += " AND c.title LIKE $t ESCAPE '!'"; args.Add(("$t", "%" + titleContains.Trim().Replace("!", "!!").Replace("%", "!%").Replace("_", "!_") + "%")); }
        return Query(c, sql + " ORDER BY c.last_ms DESC, c.id DESC LIMIT $n OFFSET $o", MapRow, [.. args]);
    });

    public int CountConversations(ConversationFilter filter) => Read(c =>
    {
        var args = new List<(string, object?)>();
        return Convert.ToInt32(Scalar(c, "SELECT count(*) FROM conversation c WHERE " + FilterSql(filter, args), [.. args]));
    });

    /// <summary>One conversation with its token sum, which includes its subagents.</summary>
    public ConversationRow? GetConversation(long id) => Read(c =>
    {
        var row = Query(c, RowSelect + " WHERE c.id=$i", MapRow, ("$i", id)).FirstOrDefault();
        if (row is null) return null;
        var t = Query(c, "SELECT coalesce(sum(u.input),0), coalesce(sum(u.cache_write),0), coalesce(sum(u.cache_read),0), coalesce(sum(u.output),0) FROM usage u JOIN conversation s ON s.id=u.conversation_id WHERE s.root_id=$i",
            r => new TokenSum(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3)), ("$i", id))[0];
        return row with { Tokens = t };
    });

    public IReadOnlyList<ConversationRow> GetSubagents(long id) => Read(c => Query(c, RowSelect + " WHERE c.root_id=$i AND c.id<>$i ORDER BY c.started_ms", MapRow, ("$i", id)));

    static string RoleSql(bool tools) => tools ? "" : " AND role<>2";

    public int CountMessages(long conversationId, bool includeTools) => Read(c =>
        Convert.ToInt32(Scalar(c, "SELECT count(*) FROM message WHERE conversation_id=$i" + RoleSql(includeTools), ("$i", conversationId))));

    public IReadOnlyList<MessageRow> GetMessages(long conversationId, bool includeTools, int offset, int count) => Read(c =>
        Query(c, "SELECT id, seq, role, at_ms, text FROM message WHERE conversation_id=$i" + RoleSql(includeTools) + " ORDER BY seq, id LIMIT $n OFFSET $o",
            r => new MessageRow(r.GetInt64(0), r.GetInt64(1), (MessageRole)r.GetInt32(2), Time(r, 3), r.GetString(4)), ("$i", conversationId), ("$n", count), ("$o", offset)));

    /// <summary>Position of a message in the list that <see cref="GetMessages"/> gives. For "jump to hit".</summary>
    public int GetMessagePosition(long messageId, bool includeTools) => Read(c => Convert.ToInt32(Scalar(c,
        "SELECT count(*) FROM message m, (SELECT conversation_id AS cid, seq AS s, id AS i FROM message WHERE id=$m) t WHERE m.conversation_id=t.cid AND (m.seq<t.s OR m.seq=t.s AND m.id<t.i)" + RoleSql(includeTools).Replace("role", "m.role"),
        ("$m", messageId))));

    /// <summary>
    /// Full-text search in user and agent messages. All words must occur; the last characters of a word can be missing.
    /// Text in double quotes is searched as a phrase.
    /// </summary>
    /// <exception cref="OperationCanceledException">The user typed on, so nobody waits for this result.</exception>
    public IReadOnlyList<SearchHit> Search(string text, ConversationFilter filter, int limit, bool newestFirst = true, CancellationToken ct = default) =>
        Search(text, filter, limit, newestFirst, SearchPlan.Auto, ct);

    /// <summary>All plans give the same rows. They differ only in the time that they need.</summary>
    internal enum SearchPlan
    {
        Auto,
        /// <summary>Reads each hit and sorts. For words with few hits.</summary>
        EachHit,
        /// <summary>Goes back in time until there are enough hits. For words that are in very many messages.</summary>
        NewestFirst,
        /// <summary>Goes through the conversations of the filter. For a repository or an agent with few messages.</summary>
        EachConversation
    }

    /// <summary>
    /// With 900,000 messages, a word like "the" has 300,000 hits. To read and sort them takes more than a second, but only the newest ones are shown.
    /// "CROSS JOIN", "INDEXED BY" and "+" fix the order of the work: a MATCH inside a loop would run again for each row.
    /// </summary>
    internal IReadOnlyList<SearchHit> Search(string text, ConversationFilter filter, int limit, bool newestFirst, SearchPlan plan, CancellationToken ct)
    {
        const int FewHits = 5000, FewMessages = 40_000;
        const string Hits = "+m.id IN (SELECT rowid FROM message_fts WHERE message_fts MATCH $q)", Order = " ORDER BY t DESC, id DESC LIMIT $n";
        ct.ThrowIfCancellationRequested();
        if (ToFtsQuery(text) is not { } q) return [];
        try
        {
            return Read(c =>
            {
                using var tx = c.BeginTransaction(deferred: true); // all steps see the same messages
                using var stop = ct.Register(() => raw.sqlite3_interrupt(c.Handle));
                var list = new List<(string, object?)> { ("$q", q), ("$n", limit) };
                var where = FilterSql(filter, list);
                (string, object?)[] args = [.. list];
                if (plan == SearchPlan.Auto)
                    plan = !newestFirst || Convert.ToInt32(Scalar(c, $"SELECT count(*) FROM (SELECT 1 FROM message_fts WHERE message_fts MATCH $q LIMIT {FewHits + 1})", args)) <= FewHits ? SearchPlan.EachHit
                        : Convert.ToInt64(Scalar(c, "SELECT coalesce(sum(c.user_count+c.assistant_count),0) FROM conversation c WHERE " + where, args)) <= FewMessages ? SearchPlan.EachConversation : SearchPlan.NewestFirst;
                var only = "";
                if (plan != SearchPlan.EachHit)
                {
                    var ids = Query(c, plan == SearchPlan.EachConversation
                        ? $"SELECT m.id AS id, coalesce(m.at_ms, c.last_ms) AS t FROM conversation c CROSS JOIN message m ON m.conversation_id=c.id WHERE {where} AND m.role<2 AND {Hits}{Order}"
                        : $"""
                            SELECT * FROM (SELECT m.id AS id, m.at_ms AS t FROM message m INDEXED BY ix_message_at CROSS JOIN conversation c ON c.id=m.conversation_id
                              WHERE m.role<2 AND m.at_ms IS NOT NULL AND {Hits} AND {where}{Order})
                            UNION ALL SELECT * FROM (SELECT m.id AS id, c.last_ms AS t FROM conversation c INDEXED BY ix_conversation_last CROSS JOIN message m INDEXED BY ix_message_undated ON m.conversation_id=c.id
                              WHERE m.role<2 AND m.at_ms IS NULL AND {Hits} AND {where}{Order}){Order}
                            """, r => r.GetInt64(0), args);
                    ct.ThrowIfCancellationRequested();
                    only = $" AND +message_fts.rowid IN ({string.Join(',', ids)})";
                }
                return Query(c, $"""
                    SELECT m.id, c.id, c.agent, c.title, m.role, m.at_ms, snippet(message_fts, 0, char(2), char(3), '…', 24)
                    FROM message_fts CROSS JOIN message m ON m.id=message_fts.rowid CROSS JOIN conversation c ON c.id=m.conversation_id
                    WHERE message_fts MATCH $q{only} AND {where} ORDER BY {(newestFirst ? "coalesce(m.at_ms, c.last_ms) DESC, m.id DESC" : "rank")} LIMIT $n
                    """, r => new SearchHit(r.GetInt64(0), r.GetInt64(1), r.GetString(2), Str(r, 3), (MessageRole)r.GetInt32(4), Time(r, 5), r.GetString(6)), args);
            });
        }
        catch (SqliteException e) when (e.SqliteErrorCode == raw.SQLITE_INTERRUPT && ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
    }

    /// <summary>User text to an FTS5 expression. Every word is quoted, so FTS operators in the text have no effect.</summary>
    internal static string? ToFtsQuery(string text)
    {
        const char quote = '"';
        var parts = new List<string>();
        int i = 0;
        while (i < text.Length)
        {
            if (char.IsWhiteSpace(text[i])) { i++; continue; }
            bool phrase = text[i] == quote;
            int start = phrase ? i + 1 : i, end = start;
            while (end < text.Length && text[end] != quote && (phrase || !char.IsWhiteSpace(text[end]))) end++;
            var word = text[start..end];
            // The tokenizer drops punctuation. A part without a letter or digit would match nothing.
            if (word.Any(char.IsLetterOrDigit)) parts.Add(quote + word + quote + (phrase ? "" : "*"));
            i = phrase ? end + 1 : end;
        }
        return parts.Count == 0 ? null : string.Join(" AND ", parts);
    }

    // ---------- conversation to repository ----------

    /// <summary>Connects conversations to repositories through their folders, edited files and remote url.</summary>
    /// <param name="conversations">Main conversation ids, or null for all.</param>
    public void MapConversations(IReadOnlyList<RepoRoots> repos, IReadOnlyCollection<long>? conversations = null)
    {
        var roots = new Dictionary<string, string>();
        foreach (var r in repos) foreach (var k in r.FolderKeys) if (k.Length > 0) roots.TryAdd(k, r.RepoId);
        string? RepoOf(string? key)
        {
            for (var k = key; !string.IsNullOrEmpty(k);)
            {
                if (roots.TryGetValue(k, out var id)) return id;
                int s = k.LastIndexOf('/');
                k = s > 0 ? k[..s] : null;
            }
            return null;
        }
        // Worktrees that are deleted now: the agents' own lists and their "git worktree add" commands tell the repository.
        foreach (var w in GetAgentWorktrees()) if (w.RepoPathKey is not null && RepoOf(w.RepoPathKey) is { } id) roots.TryAdd(w.PathKey, id);
        foreach (var a in GetRefActions())
            if (a is { Verb: GitVerb.WorktreeAdd, IsDynamic: false, PathKey: not null, FolderKey: not null } && a.Succeeded != false && RepoOf(a.FolderKey) is { } id) roots.TryAdd(a.PathKey, id);
        var urls = new Dictionary<string, string>();
        foreach (var r in repos) if (UrlKey(r.RemoteUrl) is { } u) urls.TryAdd(u, r.RepoId);

        var weight = new Dictionary<(long, string), int>();
        void Add(long conv, string? repo, int w) { if (repo is not null) weight[(conv, repo)] = weight.GetValueOrDefault((conv, repo)) + w; }
        var only = conversations?.ToHashSet();
        string where = only is null || only.Count > 400 ? "" : $" WHERE c.root_id IN ({string.Join(',', only)})";
        bool Wanted(long id) => only is null || only.Contains(id);
        Read<object?>(c =>
        {
            foreach (var (id, use, key, n) in Query(c, "SELECT c.root_id, p.use, p.path_key, p.count FROM path_use p JOIN conversation c ON c.id=p.conversation_id" + where, r => (r.GetInt64(0), r.GetInt32(1), r.GetString(2), r.GetInt32(3))))
                if (Wanted(id)) Add(id, RepoOf(key), use == (int)PathUse.Edit ? 10 * n : 1);
            foreach (var (id, folder, url) in Query(c, "SELECT c.root_id, c.folder, c.remote_url FROM conversation c" + where, r => (r.GetInt64(0), Str(r, 1), Str(r, 2))))
            {
                if (!Wanted(id)) continue;
                var repo = RepoOf(PathNorm.Key(folder));
                Add(id, repo, 5);
                if (repo is null && UrlKey(url) is { } u && urls.TryGetValue(u, out var byUrl)) Add(id, byUrl, 1);
            }
            foreach (var (id, key) in Query(c, "SELECT c.root_id, l.repo_key FROM branch_link l JOIN conversation c ON c.id=l.conversation_id" + where, r => (r.GetInt64(0), r.GetString(1))))
                if (Wanted(id)) Add(id, RepoOf(key), 1);
            return null;
        });
        Write(c =>
        {
            if (only is null) Exec(c, "DELETE FROM conversation_repo");
            else { using var del = new Prepared(c, "DELETE FROM conversation_repo WHERE conversation_id=$1", 1); foreach (var id in only) del.Run(id); }
            using var ins = new Prepared(c, "INSERT INTO conversation_repo VALUES($1,$2,$3)", 3);
            foreach (var ((conv, repo), w) in weight) ins.Run(repo, conv, w);
        });
    }

    /// <summary>"https://github.com/me/App.git" and "git@github.com:me/App" give the same key.</summary>
    internal static string? UrlKey(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        var u = url.Trim().Replace('\\', '/');
        int i = u.IndexOf("://", StringComparison.Ordinal); if (i >= 0) u = u[(i + 3)..];
        i = u.IndexOf('@'); int slash = u.IndexOf('/');
        if (i >= 0 && (slash < 0 || i < slash)) u = u[(i + 1)..];
        u = u.Replace(':', '/').TrimEnd('/').ToLowerInvariant();
        return u.EndsWith(".git", StringComparison.Ordinal) ? u[..^4] : u;
    }

    // ---------- memory of branches and worktrees ----------

    public IReadOnlyDictionary<string, RefMemory> GetRefMemory(string repoId) => Read(c =>
        Query(c, "SELECT item_key, created_ms, created_source, first_seen_ms, last_tip, path_key, gone_ms FROM ref_item WHERE repo_id=$r",
            r => new RefMemory(r.GetString(0), Time(r, 1), (DateSource)r.GetInt32(2), Time(r, 3)!.Value, Str(r, 4), Str(r, 5), Time(r, 6)), ("$r", repoId)).ToDictionary(x => x.ItemKey));

    public void SaveRefMemory(string repoId, IEnumerable<RefMemory> items) => Write(c =>
    {
        using var up = new Prepared(c, """
            INSERT INTO ref_item(repo_id,item_key,created_ms,created_source,first_seen_ms,last_tip,path_key,gone_ms) VALUES($1,$2,$3,$4,$5,$6,$7,$8)
            ON CONFLICT DO UPDATE SET created_ms=excluded.created_ms, created_source=excluded.created_source, first_seen_ms=excluded.first_seen_ms,
              last_tip=excluded.last_tip, path_key=coalesce(excluded.path_key,path_key), gone_ms=excluded.gone_ms
            """, 8);
        foreach (var m in items) up.Run(repoId, m.ItemKey, Ms(m.CreatedAt), (int)m.Source, Ms(m.FirstSeen), m.LastTip, m.PathKey, Ms(m.GoneAt));
    });

    // ---------- activity and to-do marks ----------

    public IReadOnlyList<ActivityEvent> AddActivity(IReadOnlyList<ActivityEvent> events) => events.Count == 0 ? events : Write(c =>
    {
        using var ins = new Prepared(c, "INSERT INTO activity(repo_id,kind,item_key,name,agent,agent_level,at_ms,detail) VALUES($1,$2,$3,$4,$5,$6,$7,$8) RETURNING id", 8);
        var l = events.Select(e => e with { Id = (long)ins.Scalar(e.RepoId, (int)e.Kind, e.ItemKey, e.Name, e.Agent, (int)e.AgentLevel, Ms(e.At), e.Detail)! }).ToList();
        Exec(c, "DELETE FROM activity WHERE id < (SELECT max(id) FROM activity) - 20000");
        return l;
    });

    public void SetActivityAgent(long id, string agent, ClaimLevel level) => Write(c =>
        Exec(c, "UPDATE activity SET agent=$a, agent_level=$l WHERE id=$i", ("$a", agent), ("$l", (int)level), ("$i", id)));

    public IReadOnlyList<ActivityEvent> GetActivity(string? repoId, int limit, long beforeId = long.MaxValue) => Read(c =>
        Query(c, "SELECT id, repo_id, kind, item_key, name, agent, agent_level, at_ms, detail FROM activity WHERE id<$b" + (repoId is null ? "" : " AND repo_id=$r") + " ORDER BY id DESC LIMIT $n",
            r => new ActivityEvent { Id = r.GetInt64(0), RepoId = r.GetString(1), Kind = (ActivityKind)r.GetInt32(2), ItemKey = r.GetString(3), Name = r.GetString(4), Agent = Str(r, 5), AgentLevel = (ClaimLevel)r.GetInt32(6), At = Time(r, 7)!.Value, Detail = Str(r, 8) },
            repoId is null ? [("$b", beforeId), ("$n", limit)] : [("$b", beforeId), ("$n", limit), ("$r", repoId)]));

    /// <summary>Key: "repoId|itemKey", as <see cref="TodoItem.Key"/>.</summary>
    public IReadOnlyDictionary<string, TodoMark> GetTodoMarks() => Read(c =>
        Query(c, "SELECT repo_id, item_key, fingerprint, state, until_ms FROM todo_mark", r => (Key: r.GetString(0) + "|" + r.GetString(1), Mark: new TodoMark(r.GetString(2), (TodoState)r.GetInt32(3), Time(r, 4)))).ToDictionary(x => x.Key, x => x.Mark));

    public void SetTodoMark(string repoId, string itemKey, TodoMark? mark) => SetTodoMarks([(repoId, itemKey, mark)]);

    /// <summary>All marks in one transaction.</summary>
    public void SetTodoMarks(IReadOnlyCollection<(string RepoId, string ItemKey, TodoMark? Mark)> marks)
    {
        if (marks.Count > 0) Write(c => { foreach (var (repoId, itemKey, mark) in marks) SetTodoMark(c, repoId, itemKey, mark); });
    }

    static void SetTodoMark(SqliteConnection c, string repoId, string itemKey, TodoMark? mark)
    {
        if (mark is null || mark.State == TodoState.Open) Exec(c, "DELETE FROM todo_mark WHERE repo_id=$r AND item_key=$k", ("$r", repoId), ("$k", itemKey));
        else Exec(c, "INSERT INTO todo_mark VALUES($r,$k,$f,$s,$u) ON CONFLICT DO UPDATE SET fingerprint=excluded.fingerprint, state=excluded.state, until_ms=excluded.until_ms",
            ("$r", repoId), ("$k", itemKey), ("$f", mark.Fingerprint), ("$s", (int)mark.State), ("$u", Ms(mark.SnoozedUntil)));
    }

    // ---------- merge cache and journal positions ----------

    static MergeVerdict MapVerdict(SqliteDataReader r) => new((MergeState)r.GetInt32(0), Str(r, 1), r.IsDBNull(2) ? null : r.GetInt32(2) != 0, Str(r, 3));

    MergeVerdict? IMergeCache.Get(string key, string tip, string baseTip) => Read(c =>
        Query(c, "SELECT state, merged_commit, conflicts, basis FROM merge_verdict WHERE repo_key=$r AND tip=$t AND base=$b", MapVerdict, ("$r", key), ("$t", tip), ("$b", baseTip)).FirstOrDefault());

    static readonly string MergedStates = $"{(int)MergeState.Merged},{(int)MergeState.MergedByRebase},{(int)MergeState.MergedBySquash},{(int)MergeState.MergedEarlier}";

    MergeVerdict? IMergeCache.GetMergedBefore(string key, string tip) => Read(c =>
        Query(c, $"SELECT state, merged_commit, conflicts, basis FROM merge_verdict WHERE repo_key=$r AND tip=$t AND state IN ({MergedStates}) ORDER BY at_ms DESC LIMIT 1", MapVerdict, ("$r", key), ("$t", tip)).FirstOrDefault());

    void IMergeCache.Set(string key, string tip, string baseTip, MergeVerdict v) => Write(c =>
        Exec(c, "INSERT INTO merge_verdict VALUES($r,$t,$b,$s,$m,$c,$n,$x) ON CONFLICT DO UPDATE SET state=excluded.state, merged_commit=excluded.merged_commit, conflicts=excluded.conflicts, at_ms=excluded.at_ms, basis=excluded.basis",
            ("$r", key), ("$t", tip), ("$b", baseTip), ("$s", (int)v.State), ("$m", v.MergedCommit), ("$c", v.Conflicts is { } x ? (x ? 1 : 0) : null), ("$n", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), ("$x", v.Basis)));

    (string BaseTip, MergeVerdict Verdict)? IMergeCache.GetOpenBefore(string key, string tip) => Read(c =>
        Query(c, $"SELECT state, merged_commit, conflicts, basis, base FROM merge_verdict WHERE repo_key=$r AND tip=$t AND state={(int)MergeState.NotMerged} AND basis IS NOT NULL ORDER BY at_ms DESC LIMIT 1",
            r => ((string, MergeVerdict)?)(r.GetString(4), MapVerdict(r)), ("$r", key), ("$t", tip)).FirstOrDefault());

    /// <remarks>
    /// The key is the git folder with the name of a local branch ("folder|branch"), or the folder alone for all its local branches.
    /// Of the older bases only the rows stay that <see cref="IMergeCache.GetMergedBefore"/> and <see cref="IMergeCache.GetOpenBefore"/> give.
    /// </remarks>
    void IMergeCache.Prune(string key, IReadOnlyCollection<string> tips, IReadOnlyCollection<string> baseTips)
    {
        var old = $"""
            FROM merge_verdict AS v WHERE {(key.Contains('|') ? "repo_key=$r" : "repo_key>=$r||'|' AND repo_key<$r||'}'")} AND (tip NOT IN (SELECT value FROM json_each($t))
              OR base NOT IN (SELECT value FROM json_each($b))
                AND at_ms IS NOT (SELECT max(n.at_ms) FROM merge_verdict n WHERE n.repo_key=v.repo_key AND n.tip=v.tip AND n.state IN ({MergedStates}))
                AND at_ms IS NOT (SELECT max(n.at_ms) FROM merge_verdict n WHERE n.repo_key=v.repo_key AND n.tip=v.tip AND n.state={(int)MergeState.NotMerged} AND n.basis IS NOT NULL))
            """;
        (string, object?)[] args = [("$r", key), ("$t", JsonSerializer.Serialize(tips)), ("$b", JsonSerializer.Serialize(baseTips))];
        // Usually nothing is old. Then there is no need to wait for a writer.
        if (Read(c => Convert.ToInt32(Scalar(c, $"SELECT EXISTS(SELECT 1 {old})", args))) != 0) Write(c => Exec(c, "DELETE " + old, args));
    }

    string? IMonitorState.Load(string volume) => GetValue("journal:" + volume);
    void IMonitorState.Save(string volume, string position) => SetValue("journal:" + volume, position);
}
