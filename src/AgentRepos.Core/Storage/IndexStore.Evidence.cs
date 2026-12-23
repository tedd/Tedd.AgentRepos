using AgentRepos.Core.Model;
using AgentRepos.Core.Tracking;
using Microsoft.Data.Sqlite;

namespace AgentRepos.Core.Storage;

public sealed partial class IndexStore : IEvidenceStore
{
    public long Version => Interlocked.Read(ref _version);
    public long RecordsVersion => Interlocked.Read(ref _recordsVersion);

    /// <summary>A list that is read again only after <see cref="RecordsVersion"/> has changed. Each attribution, the to-do list and the map of the chats need these lists.</summary>
    sealed class RecordList<T>(IndexStore store, Func<SqliteConnection, IReadOnlyList<T>> read)
    {
        Tuple<long, IReadOnlyList<T>>? _last;

        public IReadOnlyList<T> Get()
        {
            long version = store.RecordsVersion; // first: a change during the read gives a new version, so these rows are not used again
            if (Volatile.Read(ref _last) is { } l && l.Item1 == version) return l.Item2;
            var rows = store.Read(read);
            Volatile.Write(ref _last, new(version, rows));
            return rows;
        }
    }

    readonly RecordList<GitActionRow> _refActions;
    readonly RecordList<AgentWorktreeRow> _worktrees;
    readonly RecordList<BranchLinkRow> _links;

    const string ActionSelect = """
        SELECT c.root_id, c.agent, g.verb, g.branch, g.path_key, g.folder_key, g.started_ms, g.ended_ms, g.succeeded, g.is_dynamic, g.confirmed, g.command
        FROM git_action g JOIN conversation c ON c.id=g.conversation_id
        """;
    static GitActionRow MapAction(SqliteDataReader r) => new(r.GetInt64(0), r.GetString(1), (GitVerb)r.GetInt32(2), Str(r, 3), Str(r, 4), Str(r, 5), Time(r, 6), Time(r, 7),
        r.IsDBNull(8) ? null : r.GetInt32(8) != 0, r.GetInt32(9) != 0, r.GetInt32(10) != 0, r.GetString(11));

    static readonly string RefActionSql = ActionSelect + $" WHERE g.verb IN ({(int)GitVerb.BranchCreate},{(int)GitVerb.WorktreeAdd},{(int)GitVerb.BranchRename},{(int)GitVerb.BranchDelete},{(int)GitVerb.WorktreeRemove}) ORDER BY g.started_ms";
    public IReadOnlyList<GitActionRow> GetRefActions() => _refActions.Get();

    public IReadOnlyList<GitActionRow> GetCommitActions(DateTimeOffset from, DateTimeOffset to) => Read(c =>
        Query(c, ActionSelect + $" WHERE g.verb IN ({(int)GitVerb.Commit},{(int)GitVerb.Push}) AND g.started_ms BETWEEN $f AND $t ORDER BY g.started_ms", MapAction, ("$f", Ms(from)), ("$t", Ms(to))));

    public IReadOnlyList<PathUseRow> GetEdits(string folderKey, IReadOnlyList<string> exceptUnder) => PathUses(folderKey, exceptUnder, PathUse.Edit);
    public IReadOnlyList<PathUseRow> GetSessions(string folderKey, IReadOnlyList<string> exceptUnder) => PathUses(folderKey, exceptUnder, PathUse.WorkingFolder);

    List<PathUseRow> PathUses(string folderKey, IReadOnlyList<string> except, PathUse use)
    {
        if (folderKey.Length == 0) return [];
        return Read(c =>
        {
            using var k = c.CreateCommand();
            var sql = "SELECT c.root_id, c.agent, sum(p.count), count(*), min(p.first_ms), max(p.last_ms) FROM path_use p JOIN conversation c ON c.id=p.conversation_id " +
                      "WHERE p.use=$u AND (p.path_key=$k OR p.path_key>$a AND p.path_key<$b)";
            k.Parameters.AddWithValue("$u", (int)use); k.Parameters.AddWithValue("$k", folderKey);
            k.Parameters.AddWithValue("$a", folderKey + "/"); k.Parameters.AddWithValue("$b", AfterFolder(folderKey));
            for (int i = 0; i < except.Count; i++)
            {
                sql += $" AND NOT (p.path_key=$x{i} OR p.path_key>$y{i} AND p.path_key<$z{i})";
                k.Parameters.AddWithValue("$x" + i, except[i]); k.Parameters.AddWithValue("$y" + i, except[i] + "/"); k.Parameters.AddWithValue("$z" + i, AfterFolder(except[i]));
            }
            k.CommandText = sql + " GROUP BY c.root_id, c.agent ORDER BY 3 DESC";
            using var r = k.ExecuteReader();
            var l = new List<PathUseRow>();
            while (r.Read()) l.Add(new(r.GetInt64(0), r.GetString(1), r.GetInt32(2), r.GetInt32(3), Time(r, 4), Time(r, 5)));
            return l;
        });
    }

    public IReadOnlyDictionary<string, (string Agent, long ConversationId, DateTimeOffset? At)> GetLastEditors(IReadOnlyCollection<string> fileKeys) => Read(c =>
    {
        var d = new Dictionary<string, (string, long, DateTimeOffset?)>();
        using var k = Command(c, "SELECT c.agent, c.root_id, p.last_ms FROM path_use p JOIN conversation c ON c.id=p.conversation_id WHERE p.path_key=$p AND p.use=1 ORDER BY p.last_ms DESC LIMIT 1", ("$p", ""));
        foreach (var f in fileKeys)
        {
            k.Parameters[0].Value = f;
            using var r = k.ExecuteReader();
            if (r.Read()) d[f] = (r.GetString(0), r.GetInt64(1), Time(r, 2));
        }
        return d;
    });

    public IReadOnlyList<CommitClaimRow> GetCommitClaims(IReadOnlyCollection<string> oids) => Read(c =>
    {
        var l = new List<CommitClaimRow>();
        using var k = Command(c, "SELECT c.root_id, c.agent, x.sha, x.branch, x.at_ms FROM commit_claim x JOIN conversation c ON c.id=x.conversation_id WHERE x.sha>=$a AND x.sha<=$b", ("$a", ""), ("$b", ""));
        foreach (var o in oids)
        {
            if (o.Length < 7) continue;
            k.Parameters[0].Value = o[..7]; k.Parameters[1].Value = o;
            using var r = k.ExecuteReader();
            while (r.Read()) if (o.StartsWith(r.GetString(2), StringComparison.Ordinal)) l.Add(new(r.GetInt64(0), r.GetString(1), o, Str(r, 3), Time(r, 4)));
        }
        return l;
    });

    const string WorktreeSql = """
        SELECT c.root_id, w.agent, w.path_key, w.branch, w.source_branch, w.repo_key, w.created_ms, w.registry, w.risk_ms
        FROM agent_worktree w LEFT JOIN conversation c ON c.agent=w.agent AND c.source_id=w.source_id ORDER BY w.created_ms
        """;
    static AgentWorktreeRow MapWorktree(SqliteDataReader r) => new(Long(r, 0), r.GetString(1), r.GetString(2), Str(r, 3), Str(r, 4), Str(r, 5), r.GetInt64(6) == 0 ? null : Time(r, 6), r.GetString(7), Time(r, 8));
    public IReadOnlyList<AgentWorktreeRow> GetAgentWorktrees() => _worktrees.Get();

    const string LinkSql = "SELECT c.root_id, c.agent, l.branch, l.repo_key, l.relation, l.at_ms FROM branch_link l JOIN conversation c ON c.id=l.conversation_id";
    static BranchLinkRow MapLink(SqliteDataReader r) => new(r.GetInt64(0), r.GetString(1), r.GetString(2), NullIfEmpty(Str(r, 3)), (BranchRelation)r.GetInt32(4), Time(r, 5));
    public IReadOnlyList<BranchLinkRow> GetBranchLinks() => _links.Get();

    public IReadOnlyList<PullRequestRow> GetPullRequests() => Read(c => Query(c,
        "SELECT c.root_id, c.agent, p.url, p.number, p.repository, p.branch, p.state, p.at_ms FROM pull_request p JOIN conversation c ON c.id=p.conversation_id",
        r => new PullRequestRow(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetInt32(3), Str(r, 4), Str(r, 5), Str(r, 6), Time(r, 7))));

    public string? GetConversationTitle(long id) => Read(c => Scalar(c, "SELECT title FROM conversation WHERE id=$i", ("$i", id)) as string);

    public long? FindConversation(string agent, string prefix) => Read(c =>
    {
        if (prefix.Length < 6) return null;
        var l = Query(c, "SELECT DISTINCT root_id FROM conversation WHERE agent=$a AND source_id>=$p AND source_id<$q LIMIT 2", r => r.GetInt64(0), ("$a", agent), ("$p", prefix), ("$q", prefix + char.MaxValue));
        return l.Count == 1 ? l[0] : (long?)null;
    });
}
