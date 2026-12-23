using System.Collections.Concurrent;
using System.Globalization;
using AgentRepos.Core.Model;

namespace AgentRepos.Core.Git;

/// <summary>
/// Commits that a reset took away from a branch or from a detached HEAD, so that only the reflog has them. git deletes them after some weeks, and
/// at once with the branch or the worktree. The question is always if the work is at another place, because agents also use a reset after a squash merge
/// or to commit again. All of it costs no process when no reflog has such a line, or when a branch, remote or tag has the commits.
/// </summary>
public sealed partial class RepoReader
{
    static Dictionary<string, Drop> DropsOf(Dictionary<string, BranchBirth> births) =>
        births.Where(b => b.Value.Drop is not null).ToDictionary(b => b.Key, b => b.Value.Drop!, StringComparer.Ordinal);

    /// <summary>Id of a worktree to the commits that its HEAD left. The reftable format has no file for that.</summary>
    static Dictionary<string, Drop> ReadDetachedDrops(GitLayout at, IEnumerable<string> ids)
    {
        var res = new Dictionary<string, Drop>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in ids)
            if (GitFiles.DropOf(GitFiles.ReadReflog(Path.Combine(id.Length == 0 ? at.CommonDir : Path.Combine(at.CommonDir, "worktrees", id), "logs", "HEAD")), head: true) is { } d) res[id] = d;
        return res;
    }

    /// <summary>The commits that no branch, remote or tag has, and if a local branch has the last one.</summary>
    async Task<Dictionary<string, (int Commits, bool InLocal)>> ReadDroppedAsync(GitLayout at, List<string> bases, List<string> dropped, Dictionary<string, int> unique, CancellationToken ct)
    {
        if (dropped.Count == 0) return [];
        var r = await _git.ReadAsync(WorkDir(at), ["rev-list", "--stdin", "--ignore-missing", "--not", .. bases, "--"], string.Concat(dropped.Select(d => d + "\n")), ct: ct).ConfigureAwait(false);
        var open = r.Split('\n').ToHashSet(StringComparer.Ordinal);
        return dropped.ToDictionary(d => d, d => (unique.GetValueOrDefault(d), bases.Count > 0 && !open.Contains(d)), StringComparer.Ordinal);
    }

    static bool IsContained(string branch, RefFacts facts) => facts.AheadBehind.GetValueOrDefault(branch)?.Values.Any(c => c.Ahead == 0) == true;

    /// <param name="old">The same items before this scan.</param>
    /// <param name="test">False: only what is known already. Then a branch without an answer can stay in state Checking, and the merge test calls this method again.</param>
    async Task<(IReadOnlyList<BranchInfo> Branches, List<WorktreeInfo> Worktrees)> SettleDropsAsync(GitLayout at, IReadOnlyList<BranchInfo> branches, IReadOnlyList<WorktreeInfo> trees, IReadOnlyList<BranchInfo> old,
        Dictionary<string, Drop> ofBranches, Dictionary<string, Drop> ofTrees, RefFacts facts, List<MergeTarget> targets, RunCache cache, bool test, CancellationToken ct)
    {
        int Commits(Drop? d) => d is null ? 0 : facts.Dropped.GetValueOrDefault(d.Tip).Commits;
        var lost = new Dictionary<string, (BranchInfo Judged, bool? Lost)>(StringComparer.Ordinal);
        var tips = ofBranches.Values.Concat(ofTrees.Values).Where(d => Commits(d) > 0).ToList();
        if (tips.Count > 0)
        {
            // The same test as for a branch at this commit. When it was the tip of a branch before, the cache has the answer.
            IReadOnlyList<BranchInfo> judged = tips.DistinctBy(d => d.Tip).Select(d => new BranchInfo { Name = "", Tip = d.Tip, Ahead = Commits(d), Merge = targets.Count > 0 ? MergeState.Checking : MergeState.NotMerged }).ToList();
            judged = test ? await TestMergesAsync(at, judged, targets, (b, _) => b.Ahead, cache, ct).ConfigureAwait(false) : await ApplyVerdictsAsync(at, judged, targets, cache, ct).ConfigureAwait(false);
            foreach (var j in judged)
                lost[j.Tip] = (j, j.Merge == MergeState.Checking ? null : j.IsMerged ? false : await IsRedoneAsync(at, j.Tip, tips.Where(d => d.Tip == j.Tip).SelectMany(d => d.Later).ToList(), branches, targets, cache, test, ct).ConfigureAwait(false) is { } redone ? !redone : null);
        }

        var before = old.ToDictionary(b => b.Name, StringComparer.Ordinal);
        BranchInfo Branch(BranchInfo b)
        {
            if (ofBranches.GetValueOrDefault(b.Name) is not { } d || Commits(d) == 0) return b;
            bool empty = d.Later.Count == 0 && b.Merge != MergeState.Integration && IsContained(b.Name, facts); // the reset was the last thing that happened
            var (j, isLost) = lost[d.Tip];
            if (isLost is null)
                return before.GetValueOrDefault(b.Name) is { } o && o.Tip == b.Tip && (!empty || o.Merge == MergeState.NoCommits) ? b with { Merge = empty ? MergeState.NoCommits : b.Merge, DroppedTip = o.DroppedTip, DroppedCommits = o.DroppedCommits }
                    : empty ? b with { Merge = MergeState.Checking } : b;
            if (empty) b = b with { Merge = j.IsMerged ? j.Merge : MergeState.NoCommits, MergedInto = j.MergedInto, MergedCommit = j.MergedCommit, Conflicts = null };
            return b with { DroppedTip = isLost == true ? d.Tip : null, DroppedCommits = isLost == true ? Commits(d) : 0 };
        }
        WorktreeInfo Tree(WorktreeInfo w)
        {
            var d = w.Branch is null ? ofTrees.GetValueOrDefault(w.Id) : null;
            if (Commits(d) > 0 && lost[d!.Tip].Lost is null) return w;
            bool isLost = Commits(d) > 0 && lost[d!.Tip].Lost == true;
            return w.DroppedTip is null && !isLost ? w : w with { DroppedTip = isLost ? d!.Tip : null, DroppedCommits = isLost ? Commits(d) : 0 };
        }
        return (branches.Select(Branch).ToList(), trees.Select(Tree).ToList());
    }

    // ---------- the same work again ----------

    readonly ConcurrentDictionary<string, bool> _redone = new(StringComparer.Ordinal);

    /// <summary>
    /// An agent often takes back its commits and commits again with a correction, sometimes on another branch. That is no loss. The proof: the commits after
    /// the reset, or one open branch, change the same files and have at least half of the changed lines. Null: not tested yet.
    /// </summary>
    async Task<bool?> IsRedoneAsync(GitLayout at, string tip, List<string> later, IReadOnlyList<BranchInfo> branches, List<MergeTarget> targets, RunCache cache, bool test, CancellationToken ct)
    {
        if (await HasCopiesAsync(at, tip, later, test, ct).ConfigureAwait(false) is var copied && copied != false) return copied;
        if (targets.Count == 0) return false;
        var key = CacheKey(PathNorm.Key(GitFiles.FinalPath(at.CommonDir)), targets[0].Name);
        HashSet<int>? FilesOf(string oid) => MergeDetector.FilesOf(cache.Get(key, oid, targets[0].Tip));
        var files = FilesOf(tip);
        var others = files is not { Count: > 0 } ? [] : branches.Where(b => b.HasOpenWork && b.Tip != tip && FilesOf(b.Tip) is { } f && files.IsSubsetOf(f)).Select(b => b.Tip).Distinct().Take(5).ToList();
        if (later.Count == 0 && others.Count == 0) return false;
        var id = string.Join(' ', later.Append(tip).Concat(others));
        if (_redone.TryGetValue(id, out var known)) return known;
        if (!test) return null;

        string[] patch = ["diff-tree", "-p", "-U0", "--root", "--no-renames", "--no-ext-diff", "--no-textconv"];
        async Task<Dictionary<string, HashSet<string>>> Changes(string[] args, string? stdin = null)
        {
            var r = await _git.RunAsync(WorkDir(at), [.. patch, .. args], stdin, background: true, ct: ct).ConfigureAwait(false);
            return r.Ok ? ChangedLines(r.Out) : [];
        }
        var gone = await Changes(["--merge-base", targets[0].Tip, tip]).ConfigureAwait(false);
        bool Has(Dictionary<string, HashSet<string>> now) => gone.Count > 0 && gone.Keys.All(now.ContainsKey) && 2 * gone.Sum(f => f.Value.Count(now[f.Key].Contains)) >= gone.Sum(f => f.Value.Count);
        bool res = later.Count > 0 && Has(await Changes(["--stdin"], string.Concat(later.Select(l => l + "\n"))).ConfigureAwait(false));
        foreach (var o in others) res = res || Has(await Changes(["--merge-base", targets[0].Tip, o]).ConfigureAwait(false));
        return _redone[id] = res;
    }

    /// <summary>
    /// The history was written again (rebase, new author, filter), or the agent committed again under the same title. Then each commit has a copy on a branch,
    /// remote or tag: the same title and author time, or the same title in a later commit of this branch, or the files of the last commit are the same.
    /// A merge has no work of its own, so a merge that was taken back is no loss. Null: not tested yet.
    /// </summary>
    async Task<bool?> HasCopiesAsync(GitLayout at, string tip, List<string> later, bool test, CancellationToken ct)
    {
        var id = "copies " + string.Join(' ', later.Append(tip));
        if (_redone.TryGetValue(id, out var known)) return known;
        if (!test) return null;
        async Task<List<(string Oid, bool Merge, long At, string Tree, string Title)>> Log(params string[] args)
        {
            var r = await _git.RunAsync(WorkDir(at), ["log", "-n", "20000", "--format=%H%x00%P%x00%at%x00%T%x00%s", .. args, "--"], background: true, ct: ct).ConfigureAwait(false);
            return r.Ok ? r.Out.Split('\n').Select(l => l.Split('\0')).Where(f => f.Length == 5).Select(f => (f[0], f[1].Contains(' '), long.TryParse(f[2], out var t) ? t : 0, f[3], f[4])).ToList() : [];
        }
        var gone = await Log(tip, "--not", "--branches", "--remotes", "--tags").ConfigureAwait(false);
        if (gone.Count == 0) return _redone[id] = false;
        var own = gone.Where(c => !c.Merge).ToList();
        if (own.Count == 0) return _redone[id] = true;
        // A copy is never older than the author time of the first commit.
        var kept = await Log("--branches", "--remotes", "--tags", "--since=" + DateTimeOffset.FromUnixTimeSeconds(own.Min(c => c.At)).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)).ConfigureAwait(false);
        var copies = kept.Select(c => (c.At, c.Title)).ToHashSet();
        var titles = kept.Where(c => later.Contains(c.Oid) && c.Title.Length >= 12).Select(c => c.Title).ToHashSet(StringComparer.Ordinal); // "wip" or "fix" is no proof
        return _redone[id] = kept.Any(c => c.Tree == gone[0].Tree) || own.All(c => copies.Contains((c.At, c.Title)) || titles.Contains(c.Title));
    }

    /// <summary>File to its new and removed lines, without white space at the ends. A binary file has none.</summary>
    internal static Dictionary<string, HashSet<string>> ChangedLines(string patch)
    {
        var res = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        HashSet<string>? lines = null; bool body = false;
        foreach (var l in patch.Split('\n'))
            if (l.StartsWith("diff --git ", StringComparison.Ordinal)) { if (!res.TryGetValue(l, out lines)) res[l] = lines = new(StringComparer.Ordinal); body = false; }
            else if (l.StartsWith("@@ ", StringComparison.Ordinal)) body = true;
            else if (body && l.Length > 1 && l[0] is '+' or '-' && l[1..].Trim() is { Length: > 0 } text) lines!.Add(l[0] + text);
        return res;
    }
}
