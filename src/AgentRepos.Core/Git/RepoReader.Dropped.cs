using AgentRepos.Core.Model;

namespace AgentRepos.Core.Git;

/// <summary>
/// Commits that only a log has, because a reset, a rebase, an amend or a switch took them away from a branch or from a detached HEAD. git deletes them
/// after some weeks, and at once with the branch or the worktree. Most of them are old versions of work that is still there: agents amend, rebase and
/// commit again all day. So each of them is a question, and <see cref="FindFatesAsync"/> has the answer. All of it costs no process when a branch, remote
/// or tag has the commits.
/// </summary>
public sealed partial class RepoReader
{
    /// <param name="old">The same items before this scan.</param>
    /// <param name="test">False: only what is known already. Then a branch without an answer can stay in state Checking, and the merge test calls this method again.</param>
    async Task<(IReadOnlyList<BranchInfo> Branches, List<WorktreeInfo> Worktrees)> SettleDropsAsync(GitLayout at, IReadOnlyList<BranchInfo> branches, IReadOnlyList<WorktreeInfo> trees, IReadOnlyList<BranchInfo> old,
        RefLogs logs, RefFacts facts, List<MergeTarget> targets, RunCache cache, bool test, CancellationToken ct)
    {
        var gone = facts.Gone;
        // The same test as for a branch at this commit. When it was the tip of a branch before, the cache has the answer.
        var tips = facts.Emptied.Values.Where(gone.ContainsKey).Distinct().ToList();
        IReadOnlyList<BranchInfo> tested = tips.Select(t => new BranchInfo { Name = "", Tip = t, Ahead = From(gone, [t]).Count(), Merge = MergeState.Checking }).ToList();
        if (tips.Count > 0) tested = test ? await TestMergesAsync(at, tested, targets, (b, _) => b.Ahead, cache, ct).ConfigureAwait(false) : await ApplyVerdictsAsync(at, tested, targets, cache, ct).ConfigureAwait(false);
        var judged = tested.ToDictionary(t => t.Tip, StringComparer.Ordinal);
        var merged = From(gone, tested.Where(t => t.IsMerged).Select(t => t.Tip)).ToHashSet(StringComparer.Ordinal);
        var fates = tested.Any(t => t.Merge == MergeState.Checking) ? null : await FindFatesAsync(at, facts, logs.Commits, merged, test, ct).ConfigureAwait(false);
        var safe = fates is null ? [] : merged.Select(c => fates.Of[c].Version).ToHashSet();

        // The newest commit that is lost, the ones that it does not lead to, and how many there are. Old versions of a commit are the same loss.
        List<string> Lost(IEnumerable<string> left, HashSet<int> found, out int count)
        {
            var res = new List<string>(); HashSet<string> seen = [], held = []; count = 0;
            foreach (var tip in left.Reverse())
                foreach (var c in From(gone, [tip], seen))
                {
                    if (fates!.Of[c] is not { Proof: null } fate || safe.Contains(fate.Version) || !found.Add(fate.Version)) continue;
                    count++;
                    if (held.Contains(c)) continue;
                    res.Add(c);
                    foreach (var _ in From(gone, [c], held)) { }
                }
            return res;
        }

        var before = old.ToDictionary(b => b.Name, StringComparer.Ordinal);
        var told = new HashSet<int>();
        BranchInfo Branch(BranchInfo b)
        {
            if (logs.Births.GetValueOrDefault(b.Name)?.Trail is not { } trail) return b;
            var was = before.GetValueOrDefault(b.Name);
            var emptied = b.Merge == MergeState.Integration ? null : facts.Emptied.GetValueOrDefault(b.Name); // the reset was the last thing that happened
            if (fates is null && trail.Left.Any(gone.ContainsKey))
            {
                // "Merged" and "no own commits" say that nothing is left to do, and that is not known yet
                if ((b.IsMerged || emptied is not null) && !(was?.Tip == b.Tip && was.Merge == (emptied is null ? b.Merge : MergeState.NoCommits))) b = b with { Merge = MergeState.Checking, MergedInto = null, MergedCommit = null };
                return was?.DroppedTip is { } known && gone.ContainsKey(known) ? b with { DroppedTip = known, DroppedCommits = was.DroppedCommits, OtherDroppedTips = was.OtherDroppedTips } : b;
            }
            if (emptied is not null) b = judged.GetValueOrDefault(emptied) is { IsMerged: true } j ? b with { Merge = j.Merge, MergedInto = j.MergedInto, MergedCommit = j.MergedCommit, Conflicts = null } : b with { Merge = MergeState.NoCommits, MergedInto = null, MergedCommit = null, Conflicts = null };
            var found = new HashSet<int>();
            var lost = Lost(trail.Left, found, out int n);
            told.UnionWith(found);
            return lost.Count == 0 && b.DroppedTip is null ? b : b with { DroppedTip = lost.FirstOrDefault(), DroppedCommits = n, OtherDroppedTips = [.. lost.Skip(1)] };
        }
        WorktreeInfo Tree(WorktreeInfo w)
        {
            if (!logs.Heads.TryGetValue(w.Id, out var trail)) return w;
            if (fates is null && w.DroppedTip is { } known && gone.ContainsKey(known)) return w;
            int n = 0;
            // The log of a branch leads to them too
            List<string> lost = fates is null ? [] : Lost(trail.Left, [.. told], out n);
            return lost.Count == 0 && w.DroppedTip is null ? w : w with { DroppedTip = lost.FirstOrDefault(), DroppedCommits = n, OtherDroppedTips = [.. lost.Skip(1)] };
        }
        var settled = branches.Select(Branch).ToList();
        return (settled, trees.Select(Tree).ToList());
    }

    /// <summary>These commits and all before them, each one before its parents when the history is a line.</summary>
    /// <param name="seen">Leaves these commits out, and gets the new ones.</param>
    static IEnumerable<string> From(Dictionary<string, GraphCommit> graph, IEnumerable<string> tips, HashSet<string>? seen = null)
    {
        seen ??= new(StringComparer.Ordinal);
        var todo = new Stack<string>(tips);
        while (todo.TryPop(out var c))
        {
            if (!graph.TryGetValue(c, out var commit) || !seen.Add(c)) continue;
            yield return c;
            foreach (var p in commit.Parents.Reverse()) todo.Push(p);
        }
    }
}
