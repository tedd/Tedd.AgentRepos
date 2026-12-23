using AgentRepos.Core.Model;
using AgentRepos.Core.Storage;

namespace AgentRepos.Core.Engine;

/// <summary>
/// Remembers when each branch and worktree was created and last seen. git forgets the creation time after about 90 days,
/// so the first time that the app reads is kept for good.
/// </summary>
static class RefMemoryKeeper
{
    /// <param name="memory">Is changed in place.</param>
    /// <param name="firstScan">On the first scan of a repository, "first seen" says nothing about the age of an item.</param>
    /// <returns>The snapshot with the remembered dates, and the records that must be saved.</returns>
    public static (RepoSnapshot Snapshot, List<RefMemory> Changed) Apply(RepoSnapshot snap, Dictionary<string, RefMemory> memory, bool firstScan, DateTimeOffset now)
    {
        var changed = new List<RefMemory>();
        var seen = new HashSet<string>();

        (DateTimeOffset?, DateSource) One(string key, DateTimeOffset? created, DateSource source, string tip, string? pathKey)
        {
            seen.Add(key);
            memory.TryGetValue(key, out var old);
            // The same name with a later creation time is a new item. So is one that was gone.
            // Two folder dates are compared only for a worktree: a branch can take the date of another worktree later.
            bool recreated = old is not null && (old.GoneAt is not null || created - old.CreatedAt > TimeSpan.FromSeconds(5)
                && (source is DateSource.Reflog && old.Source is DateSource.Reflog or DateSource.WorktreeFolder || source is DateSource.WorktreeFolder && old.Source is DateSource.WorktreeFolder && pathKey is not null));
            bool isNew = old is null || recreated;
            if (isNew) old = new(key, null, DateSource.Unknown, now, null, null, null);
            var next = old! with { LastTip = tip, PathKey = pathKey ?? old.PathKey, GoneAt = null };
            if (created is not null && (old!.CreatedAt is null || Rank(source) > Rank(old.Source))) next = next with { CreatedAt = created, Source = source };
            else if (isNew && !firstScan) next = next with { CreatedAt = now, Source = DateSource.FirstSeen };
            if (!memory.TryGetValue(key, out var was) || was != next) { memory[key] = next; changed.Add(next); }
            return (next.CreatedAt, next.Source);
        }

        var branches = snap.Branches.Select(b =>
        {
            var (at, src) = One(b.Key, b.CreatedAt, b.CreatedSource, b.Tip, null);
            return at == b.CreatedAt && src == b.CreatedSource ? b : b with { CreatedAt = at, CreatedSource = src };
        }).ToList();
        var worktrees = snap.Worktrees.Select(w =>
        {
            if (w.IsMain) return w;
            var (at, src) = One(w.Key, w.CreatedAt, w.CreatedSource, w.Head, PathNorm.Key(w.Path));
            return at == w.CreatedAt && src == w.CreatedSource ? w : w with { CreatedAt = at, CreatedSource = src };
        }).ToList();
        foreach (var (key, m) in memory.ToList())
            if (m.GoneAt is null && !seen.Contains(key)) { memory[key] = m with { GoneAt = now }; changed.Add(memory[key]); }
        return (snap with { Branches = branches, Worktrees = worktrees }, changed);
    }

    /// <summary>For items without a date: the time in the agent's own record.</summary>
    public static RepoSnapshot UseAgentDates(RepoSnapshot snap, IReadOnlyDictionary<string, ItemAttribution> attribution)
    {
        DateTimeOffset? Of(string key) => attribution.TryGetValue(key, out var a) && a.Creator is { Level: >= ClaimLevel.Probable, At: { } at } ? at : null;
        bool Needs(DateSource s, DateTimeOffset? at) => at is null || s is DateSource.FirstSeen or DateSource.Unknown;
        if (!snap.Branches.Any(b => Needs(b.CreatedSource, b.CreatedAt) && Of(b.Key) is not null) && !snap.Worktrees.Any(w => Needs(w.CreatedSource, w.CreatedAt) && Of(w.Key) is not null)) return snap;
        return snap with
        {
            Branches = snap.Branches.Select(b => Needs(b.CreatedSource, b.CreatedAt) && Of(b.Key) is { } t ? b with { CreatedAt = t, CreatedSource = DateSource.AgentRecord } : b).ToList(),
            Worktrees = snap.Worktrees.Select(w => Needs(w.CreatedSource, w.CreatedAt) && Of(w.Key) is { } t ? w with { CreatedAt = t, CreatedSource = DateSource.AgentRecord } : w).ToList()
        };
    }

    static int Rank(DateSource s) => s switch { DateSource.Reflog => 4, DateSource.WorktreeFolder => 3, DateSource.AgentRecord => 2, DateSource.FirstSeen => 1, _ => 0 };
}
