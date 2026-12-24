using AgentRepos.Core.Model;

namespace AgentRepos.Core.Storage;

/// <summary>Queries that only the engine needs.</summary>
public sealed partial class IndexStore
{
    /// <summary>Repositories that have at least one of the conversations.</summary>
    public IReadOnlySet<string> GetReposOf(IReadOnlyCollection<long> conversations) => Read(c =>
    {
        var set = new HashSet<string>();
        foreach (var part in conversations.Chunk(500))
            foreach (var r in Query(c, $"SELECT DISTINCT repo_id FROM conversation_repo WHERE conversation_id IN ({string.Join(',', part)})", r => r.GetString(0))) set.Add(r);
        return set;
    });

    /// <summary>The repository that each conversation worked in most. A conversation without a repository is not in the result.</summary>
    public IReadOnlyDictionary<long, string> GetMainRepos(IReadOnlyCollection<long> conversations) => Read(c =>
    {
        var map = new Dictionary<long, string>();
        foreach (var part in conversations.Distinct().Chunk(500))
            foreach (var (id, repo) in Query(c, $"SELECT conversation_id, repo_id FROM conversation_repo WHERE conversation_id IN ({string.Join(',', part)}) ORDER BY weight DESC, repo_id", r => (r.GetInt64(0), r.GetString(1)))) map.TryAdd(id, repo);
        return map;
    });

    /// <summary>Working folders of conversations that belong to no known repository, newest first.</summary>
    public IReadOnlyList<(string Folder, string Agent, int Count, DateTimeOffset? Last)> GetFoldersWithoutRepo() => Read(c =>
        Query(c, """
            SELECT c.folder, c.agent, count(*), max(c.last_ms) FROM conversation c
            WHERE c.kind=0 AND c.folder IS NOT NULL AND NOT EXISTS(SELECT 1 FROM conversation_repo r WHERE r.conversation_id=c.id)
            GROUP BY c.folder COLLATE NOCASE, c.agent ORDER BY 4 DESC LIMIT 3000
            """, r => (r.GetString(0), r.GetString(1), r.GetInt32(2), Time(r, 3))));

    /// <summary>The latest activity without an agent, so that a later agent record can complete it.</summary>
    public IReadOnlyList<ActivityEvent> GetUnattributedActivity(string repoId, DateTimeOffset since) =>
        GetActivity(repoId, 200).Where(e => e.Agent is null && e.At >= since && e.Kind is ActivityKind.BranchCreated or ActivityKind.WorktreeCreated).ToList();
}
