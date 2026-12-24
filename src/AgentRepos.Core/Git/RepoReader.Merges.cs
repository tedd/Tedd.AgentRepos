using AgentRepos.Core.Model;

namespace AgentRepos.Core.Git;

public sealed partial class RepoReader
{
    /// <summary>A commit to test against, and the name of the local branch that it belongs to.</summary>
    sealed record MergeTarget(string Name, string Tip);

    /// <summary>The tips of the local branches. When one of refs/heads/X and refs/remotes/origin/X contains the other, only the newer one is needed.</summary>
    static List<MergeTarget> Targets(List<LocalBranch> locals, RefFacts facts)
    {
        var list = new List<MergeTarget>();
        foreach (var l in locals)
        {
            if (l is { Head: { } head, Remote: { } remote } && head != remote && facts.AheadBehind.GetValueOrDefault(l.Name) is { } counts && counts.TryGetValue(remote, out var c))
            {
                if (c.Ahead > 0) list.Add(new(l.Name, head));
                if (c.Behind > 0) list.Add(new(l.Name, remote));
            }
            else foreach (var t in l.Tips) list.Add(new(l.Name, t));
        }
        return list;
    }

    /// <summary>
    /// The key has the name of the local branch. So the cache can tell where the work went, and a verdict for a branch
    /// that is not a local branch any more does not count. The number changes with the rules of the test: "merged" stays for good, so a wrong old answer would too.
    /// </summary>
    static string CacheKey(string commonKey, string localBranch) => commonKey + "|2|" + localBranch;

    static bool IsMerged(MergeVerdict? v) => v?.State is MergeState.Merged or MergeState.MergedByRebase or MergeState.MergedBySquash or MergeState.MergedEarlier;

    static BranchInfo Merged(BranchInfo b, MergeVerdict v, string into) => b with
    {
        Merge = v.State, MergedInto = into, MergedCommit = v.State is MergeState.MergedBySquash or MergeState.MergedEarlier ? MergeDetector.ExactCommitOf(v) : null, Conflicts = null
    };

    /// <summary>Settles the branches in state Checking for which the cache has an answer.</summary>
    async Task<IReadOnlyList<BranchInfo>> ApplyVerdictsAsync(GitLayout at, IReadOnlyList<BranchInfo> branches, List<MergeTarget> targets, RunCache cache, CancellationToken ct)
    {
        if (targets.Count == 0) return branches;
        var common = PathNorm.Key(GitFiles.FinalPath(at.CommonDir));
        var res = branches.ToList();
        var earlier = new List<(int Index, MergeTarget Target, MergeVerdict Verdict)>();
        for (int i = 0; i < res.Count; i++)
        {
            if (res[i].Merge != MergeState.Checking) continue;
            var verdicts = targets.Select(t => cache.Get(CacheKey(common, t.Name), res[i].Tip, t.Tip)).ToList();
            int into = verdicts.FindIndex(IsMerged);
            if (into >= 0) res[i] = Merged(res[i], verdicts[into]!, targets[into].Name);
            else if (!verdicts.Contains(null)) res[i] = res[i] with { Merge = verdicts.All(v => v!.State == MergeState.Unrelated) ? MergeState.Unrelated : MergeState.NotMerged, Conflicts = verdicts[0]!.Conflicts };
            else foreach (var t in targets.DistinctBy(t => t.Name)) if (cache.GetMergedBefore(CacheKey(common, t.Name), res[i].Tip) is { } v) earlier.Add((i, t, v));
        }
        // Merged work stays merged while the local branch only moves forward. After a reset the merge can be gone.
        foreach (var group in earlier.GroupBy(e => e.Target.Name))
        {
            var proofs = group.Select(e => MergeDetector.ProofOf(e.Verdict)).OfType<string>().Distinct().ToList();
            HashSet<string>? lost = [];
            if (proofs.Count > 0)
            {
                var r = await _git.RunAsync(WorkDir(at), ["rev-list", "--stdin", "--not", .. targets.Where(t => t.Name == group.Key).Select(t => t.Tip), "--"], string.Concat(proofs.Select(p => p + "\n")), ct: ct).ConfigureAwait(false);
                lost = r.Ok ? r.Out.Split('\n').ToHashSet() : null; // fails when a commit does not exist any more: then test again
            }
            foreach (var (i, target, v) in group)
            {
                var proof = MergeDetector.ProofOf(v);
                if (res[i].Merge != MergeState.Checking || proof is not null && (lost is null || lost.Contains(proof))) continue;
                cache.Set(CacheKey(common, target.Name), res[i].Tip, target.Tip, v);
                res[i] = Merged(res[i], v, target.Name);
            }
        }
        return res;
    }

    /// <summary>Tests the branches in state Checking for which the cache has no answer.</summary>
    /// <param name="ahead">Number of commits that a target lacks, or -1 to leave the branch out.</param>
    async Task<IReadOnlyList<BranchInfo>> TestMergesAsync(GitLayout at, IReadOnlyList<BranchInfo> branches, List<MergeTarget> targets, Func<BranchInfo, string, int> ahead, RunCache results, CancellationToken ct)
    {
        var common = PathNorm.Key(GitFiles.FinalPath(at.CommonDir));
        branches = await ApplyVerdictsAsync(at, branches, targets, results, ct).ConfigureAwait(false);
        foreach (var target in targets)
        {
            var key = CacheKey(common, target.Name);
            var todo = new List<(string Tip, int Ahead)>();
            foreach (var b in branches.Where(b => b.Merge == MergeState.Checking && results.Get(key, b.Tip, target.Tip) is null).DistinctBy(b => b.Tip))
                if (ahead(b, target.Tip) is not 0 and var n) { if (n > 0) todo.Add((b.Tip, n)); }
                else results.SetForThisRun(key, b.Tip, target.Tip, new(MergeState.Merged, null, null)); // merged since the snapshot
            var problem = await _detector.DetectAsync(WorkDir(at), at.CommonDir, target.Tip, todo, tip => results.GetOpenBefore(key, tip), (tip, verdict, store) =>
            {
                if (store) results.Set(key, tip, target.Tip, verdict); else results.SetForThisRun(key, tip, target.Tip, verdict);
            }, ct).ConfigureAwait(false);
            results.Problem ??= problem;
            // A branch that is in one local branch needs no test against the others
            branches = await ApplyVerdictsAsync(at, branches, targets, results, ct).ConfigureAwait(false);
        }
        return branches;
    }

    public Task<RepoSnapshot> ResolveMergesAsync(RepoConfig repo, RepoSnapshot snapshot, IMergeCache cache, CancellationToken ct) => Task.Run(async () =>
    {
        if (snapshot.State != RepoState.Ok || !snapshot.Branches.Any(b => b.Merge == MergeState.Checking) || GitFiles.Find(snapshot.Path, up: false) is not { } at) return snapshot;
        try
        {
            // The tips again, because a verdict belongs to an exact pair of commits. Costs one process when nothing moved.
            var refs = await ReadRefsAsync(at, ct).ConfigureAwait(false);
            var (locals, _) = LocalBranchesOf(snapshot.LocalBranches, refs, snapshot, null);
            static bool Detached(WorktreeInfo w) => w.Branch is null && w.Head.Length > 0;
            var logs = await ReadLogsAsync(at, refs.Branches, snapshot.Worktrees.Select(w => (w.Id, Detached(w))), ct).ConfigureAwait(false);
            var facts = await ReadFactsAsync(at, refs, locals, snapshot.Worktrees.Where(Detached).Select(w => w.Head), logs, ct).ConfigureAwait(false);
            var targets = Targets(locals, facts);
            var results = new RunCache(cache);
            // A branch that waits only for the answer about its reset has no commits. When it moved since the snapshot, the next scan has the answer.
            int Ahead(BranchInfo b, string target) => refs.Oids.GetValueOrDefault(Heads + b.Name) == b.Tip && facts.AheadBehind.GetValueOrDefault(b.Name) is { } c && c.TryGetValue(target, out var n) ? n.Ahead : b.Ahead == 0 ? -1 : b.Ahead;
            var branches = await TestMergesAsync(at, snapshot.Branches, targets, Ahead, results, ct).ConfigureAwait(false);
            // A log belongs to the present place of the branch
            foreach (var b in branches) if (refs.Oids.GetValueOrDefault(Heads + b.Name) != b.Tip) logs.Births.Remove(b.Name);
            var (tested, worktrees) = (branches, snapshot.Worktrees);
            Task<(IReadOnlyList<BranchInfo>, List<WorktreeInfo>)> Settle(bool test) => SettleDropsAsync(at, tested, snapshot.Worktrees, snapshot.Branches, logs, facts, targets, results, test, ct);
            try { (branches, worktrees) = await Settle(test: true).ConfigureAwait(false); }
            catch (TimeoutException x)
            {
                // The branches with an open question must wait. Without the answer an empty one looks like a merged one.
                results.Problem ??= x.Message;
                (branches, worktrees) = await Settle(test: false).ConfigureAwait(false);
            }

            var tips = branches.Concat(refs.Branches).Select(b => b.Tip).Concat(facts.Emptied.Values).ToHashSet(StringComparer.Ordinal);
            _detector.KeepOnly(at.CommonDir, tips);
            var common = PathNorm.Key(GitFiles.FinalPath(at.CommonDir));
            foreach (var group in targets.GroupBy(t => t.Name)) cache.Prune(CacheKey(common, group.Key), tips, [.. group.Select(t => t.Tip)]);
            return snapshot with { Branches = branches, Worktrees = worktrees, Error = results.Problem is { } p ? WithMergeProblem("is not complete: " + p) : WithMergeProblem(null) };
        }
        catch (Exception x) when (x is not OperationCanceledException)
        {
            // The branches stay in state Checking. The next run goes on with what is in the cache.
            return snapshot with { Error = WithMergeProblem("failed: " + Explain(x).Error) };
        }

        // What the scan could not read is still true
        string? WithMergeProblem(string? text)
        {
            const string start = "The merge test ";
            var lines = (snapshot.Error?.Split('\n') ?? []).Where(l => !l.StartsWith(start, StringComparison.Ordinal)).Concat(text is null ? [] : [start + text.ReplaceLineEndings(" ")]).ToList();
            return lines.Count == 0 ? null : string.Join("\n", lines);
        }
    }, ct);

    /// <summary>The cache of the app, and in front of it the results that must not be stored because a test failed.</summary>
    sealed class RunCache(IMergeCache store) : IMergeCache
    {
        readonly Dictionary<(string, string, string), MergeVerdict> _run = [];
        readonly Lock _lock = new();

        /// <summary>Why the test of some branches was not possible in this run.</summary>
        public string? Problem { get; set; }

        public MergeVerdict? Get(string key, string tip, string baseTip) { lock (_lock) return _run.TryGetValue((key, tip, baseTip), out var v) ? v : store.Get(key, tip, baseTip); }
        public void Set(string key, string tip, string baseTip, MergeVerdict verdict) { lock (_lock) store.Set(key, tip, baseTip, verdict); }
        public MergeVerdict? GetMergedBefore(string key, string tip) { lock (_lock) return store.GetMergedBefore(key, tip); }
        public (string BaseTip, MergeVerdict Verdict)? GetOpenBefore(string key, string tip) { lock (_lock) return store.GetOpenBefore(key, tip); }
        public void Prune(string key, IReadOnlyCollection<string> tips, IReadOnlyCollection<string> baseTips) { lock (_lock) store.Prune(key, tips, baseTips); }
        public void SetForThisRun(string key, string tip, string baseTip, MergeVerdict verdict) { lock (_lock) _run[(key, tip, baseTip)] = verdict; }
    }
}
