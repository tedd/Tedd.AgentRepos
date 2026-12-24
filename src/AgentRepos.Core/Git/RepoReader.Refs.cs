using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using AgentRepos.Core.Model;

namespace AgentRepos.Core.Git;

public sealed partial class RepoReader
{
    const string Heads = "refs/heads/", Remotes = "refs/remotes/", Origin = Remotes + "origin/", Snapshots = "refs/codex/snapshots/";

    /// <summary>One local branch of the user: its name and the tips of refs/heads/X and refs/remotes/origin/X that exist.</summary>
    sealed record LocalBranch(string Name, string? Head, string? Remote)
    {
        public IEnumerable<string> Tips => new[] { Head, Remote }.OfType<string>().Distinct();
    }

    /// <param name="Oids">All branches, remote branches and tags: full name to object id.</param>
    /// <param name="Text">The raw answer of git. The same text means that no ref moved.</param>
    sealed record RefList(Dictionary<string, string> Oids, List<BranchInfo> Branches, List<HiddenWork> Snapshots, string? OriginHead, string Text);

    /// <summary>Numbers that need a walk through the history. They stay valid while no ref moves.</summary>
    /// <param name="AheadBehind">Branch name to (ahead, behind) for each tip of the local branches.</param>
    /// <param name="Held">Commits of detached HEADs, of snapshots and of the last fetch. No ref of the user has them, but they are safe now.</param>
    /// <param name="Gone">Commits that only a log has.</param>
    /// <param name="Emptied">Branch to the last commit that it had before it moved to a commit of a local branch. No local branch has that one.</param>
    /// <param name="OldProofs">Of the commits that proved in an earlier scan that work is still there: the ones that are on no ref any more.</param>
    sealed record RefFacts(string Key, Dictionary<string, Dictionary<string, (int Ahead, int Behind)>> AheadBehind, Dictionary<string, int> Unpushed, Dictionary<string, int> Unique,
        List<string> Held, Dictionary<string, GraphCommit> Gone, Dictionary<string, string> Emptied, HashSet<string> OldProofs);

    readonly ConcurrentDictionary<string, RefFacts> _facts = new();
    /// <summary>Repository to old ids that git cannot walk any more.</summary>
    readonly ConcurrentDictionary<string, HashSet<string>> _broken = new();

    /// <summary>One process for all refs. Never --all or all refs: Codex keeps thousands of its own below refs/codex.</summary>
    async Task<RefList> ReadRefsAsync(GitLayout at, CancellationToken ct)
    {
        const string format = "--format=%(refname)%00%(objectname)%00%(objecttype)%00%(symref)%00%(committerdate:unix)%00%(upstream)%00%(authorname)%00%(*objectname)%00%(contents:subject)";
        var text = await _git.ReadAsync(WorkDir(at), ["for-each-ref", format, "refs/heads", "refs/remotes", "refs/tags", "refs/codex/snapshots"], ct: ct).ConfigureAwait(false);
        var oids = new Dictionary<string, string>(StringComparer.Ordinal);
        var branches = new List<BranchInfo>(); var snapshots = new List<HiddenWork>(); string? originHead = null;
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var f = line.Split('\0');
            if (f.Length < 9) continue;
            var (name, oid) = (f[0], f[1]);
            if (name.StartsWith(Snapshots, StringComparison.Ordinal))
            {
                if (f[2] == "commit") snapshots.Add(new(name, oid, GitFiles.Unix(f[4]), f[8], 0)); // others can be trees
                continue;
            }
            if (f[3].Length > 0 && name.StartsWith("refs/remotes/", StringComparison.Ordinal)) { if (name == Origin + "HEAD") originHead = f[3]; continue; }
            oids[name] = f[7].Length > 0 ? f[7] : oid; // an annotated tag is an object of its own: take its commit
            if (name.StartsWith(Heads, StringComparison.Ordinal))
                branches.Add(new() { Name = name[Heads.Length..], Tip = oid, TipDate = GitFiles.Unix(f[4]), Upstream = f[5].Length == 0 ? null : f[5], TipAuthor = f[6], TipSubject = f[8] });
        }
        // git prints the upstream also when it is gone. %(upstream:track) would tell, but it counts commits for each branch.
        for (int i = 0; i < branches.Count; i++)
            if (branches[i].Upstream is { } u && !oids.ContainsKey(u)) branches[i] = branches[i] with { UpstreamGone = true };
        return new(oids, branches.Select(b => b.Upstream is null ? b : b with { Upstream = ShortName(b.Upstream) }).ToList(), snapshots, originHead, text);
    }

    static string ShortName(string name) => name.StartsWith("refs/remotes/", StringComparison.Ordinal) ? name[13..] : name.StartsWith(Heads, StringComparison.Ordinal) ? name[Heads.Length..] : name;

    /// <summary>For a repository that git refuses to read.</summary>
    static RefList RefsFromFiles(GitLayout at)
    {
        var oids = GitFiles.ReadRefs(at.CommonDir, "refs/");
        var branches = oids.Where(r => r.Key.StartsWith(Heads, StringComparison.Ordinal)).OrderBy(r => r.Key, StringComparer.Ordinal).Select(r => new BranchInfo { Name = r.Key[Heads.Length..], Tip = r.Value }).ToList();
        return new(oids, branches, [], GitFiles.SymbolicRef(at.CommonDir, Origin + "HEAD"), "");
    }

    /// <summary>
    /// main, else the default branch of origin, else master, else the answer of the last scan, else trunk or develop. Without all of them the branch
    /// of the main checkout is a guess: an agent can have changed it. Null: the repository has no commits.
    /// </summary>
    static (string? Name, bool Guessed) AutomaticLocalBranch(RefList refs, RepoSnapshot? last, string? mainCheckout)
    {
        bool Exists(string? n) => n is not null && RefsOf(n).Any(refs.Oids.ContainsKey);
        var byOrigin = refs.OriginHead is { } h && h.StartsWith(Origin, StringComparison.Ordinal) ? h[Origin.Length..] : null;
        if (new[] { "main", byOrigin, "master" }.FirstOrDefault(Exists) is { } usual) return (usual, false);
        if (last?.LocalBranches.FirstOrDefault(Exists) is { } before) return (before, last.LocalBranchGuessed);
        if (new[] { "trunk", "develop" }.FirstOrDefault(Exists) is { } other) return (other, false);
        return Exists(mainCheckout) ? (mainCheckout, true) : default;
    }

    /// <summary>The configured names that exist, else the automatic one.</summary>
    static (List<LocalBranch> List, bool Guessed) LocalBranchesOf(IEnumerable<string> configured, RefList refs, RepoSnapshot? last, string? mainCheckout)
    {
        LocalBranch? Find(string? n) => n is null ? null : new LocalBranch(n, refs.Oids.GetValueOrDefault(Heads + n), refs.Oids.GetValueOrDefault(Origin + n)) is var l && l.Tips.Any() ? l : null;
        var list = configured.Select(n => n.Trim()).Distinct().Select(Find).OfType<LocalBranch>().ToList();
        if (list.Count > 0) return (list, false);
        var (name, guessed) = AutomaticLocalBranch(refs, last, mainCheckout);
        return Find(name) is { } auto ? ([auto], guessed) : ([], false);
    }

    /// <summary>
    /// The remote-tracking ref that is the copy of a branch: the one with the same name, or an upstream with a name that no other branch has.
    /// A new branch from origin/main can have that one as its upstream, but origin/main is not its copy.
    /// </summary>
    static string? RemoteCopyOf(BranchInfo b, RefList refs, List<LocalBranch> locals)
    {
        var upstream = b.Upstream is { } u && refs.Oids.ContainsKey(Remotes + u) ? u : null;
        if (upstream?.EndsWith("/" + b.Name, StringComparison.Ordinal) == true) return Remotes + upstream;
        if (refs.Oids.ContainsKey(Origin + b.Name)) return Origin + b.Name;
        return upstream?[(upstream.IndexOf('/') + 1)..] is { } name && !refs.Oids.ContainsKey(Heads + name) && locals.All(l => l.Name != name) ? Remotes + upstream : null;
    }

    /// <summary>
    /// A clone of a single branch has no remote-tracking refs for the other ones, so that only the configuration tells where "git push -u" sent a branch.
    /// The time of the file alone proves nothing, because each change of a setting moves it. So its commits are on the remote only when the section is new
    /// since the last scan and the branch did not move after it, and then for as long as the branch stays there.
    /// </summary>
    static BranchInfo WithConfiguredUpstream(BranchInfo b, GitLayout at, List<(string Section, string? Sub, string Key, string Value)> config, RepoSnapshot old)
    {
        var own = config.Where(c => c.Section == "branch" && c.Sub == b.Name).ToList();
        string? Value(string key) => own.LastOrDefault(c => c.Key == key).Value;
        if (Value("remote") is not { Length: > 0 } remote || remote == "." || Value("merge") is not { } merge || !merge.StartsWith(Heads, StringComparison.Ordinal)) return b;
        var upstream = remote + "/" + merge[Heads.Length..];
        var before = old.Branches.FirstOrDefault(o => o.Name == b.Name);
        bool pushed = before?.Upstream == upstream ? before.Tip == b.Tip && before.Unpushed == 0
            : old.Branches.Count > 0 && own.Count == 2 && config[^1] is { Section: "branch" } last && last.Sub == b.Name
                && GitFiles.LastEntry(GitFiles.LogOf(at.CommonDir, Heads + b.Name)) is { } moved && GitFiles.WriteTime(Path.Combine(at.CommonDir, "config")) >= moved.AddSeconds(1); // the log has whole seconds
        return b with { Upstream = upstream, Unpushed = pushed ? 0 : b.Unpushed };
    }

    async Task<RepoSnapshot> ReadStructureAsync(RepoConfig repo, RepoSnapshot old, GitLayout at, bool readRefs, IMergeCache cache, CancellationToken ct)
    {
        var trees = await ReadWorktreesAsync(at, ct).ConfigureAwait(false);
        // A new worktree usually comes with a new branch, and a detached HEAD needs a count of its commits
        var known = old.Branches.Select(b => b.Name).ToHashSet(StringComparer.Ordinal);
        var counted = old.Worktrees.Where(w => w.Branch is null).Select(w => (w.Id, w.Head)).ToHashSet();
        // A folder that changes its branch can leave commits of a detached HEAD
        var was = old.Worktrees.ToDictionary(w => w.Id, w => w.Branch, StringComparer.OrdinalIgnoreCase);
        readRefs |= trees.Any(t => t.Branch is not null ? !known.Contains(t.Branch) || was.GetValueOrDefault(t.Id, t.Branch) != t.Branch : t.HeadOid is not null && !counted.Contains((t.Id, t.HeadOid)));

        var branches = old.Branches; var local = old.LocalBranches; bool guessed = old.LocalBranchGuessed; var hidden = old.Hidden; RefFacts? facts; RefLogs? logs = null; List<WorktreeInfo>? worktrees = null;
        if (readRefs)
        {
            var refs = await ReadRefsAsync(at, ct).ConfigureAwait(false);
            (var locals, guessed) = LocalBranchesOf(repo.LocalBranches, refs, old, trees.FirstOrDefault(t => t.Id.Length == 0)?.Branch);
            logs = await ReadLogsAsync(at, refs.Branches, trees.Select(t => (t.Id, t.HeadOid is not null)), ct).ConfigureAwait(false);
            facts = await ReadFactsAsync(at, refs, locals, trees.Select(t => t.HeadOid).OfType<string>(), logs, ct).ConfigureAwait(false);
            var config = GitFiles.ReadConfig(at.CommonDir, out _);
            var before = old.Branches.ToDictionary(b => b.Name, StringComparer.Ordinal);
            branches = refs.Branches.Select(b => Describe(b, locals, facts, logs.Births.GetValueOrDefault(b.Name), before.GetValueOrDefault(b.Name)) with { RemoteCopyAt = RemoteCopyOf(b, refs, locals) is { } copy ? GitFiles.LastEntry(GitFiles.LogOf(at.CommonDir, copy)) : null })
                .Select(b => b.Upstream is null ? WithConfiguredUpstream(b, at, config, old) : b)
                .Select(b => b is { IsLocalBranch: true, Unpushed: > 0 } ? b with { MovedAt = GitFiles.LastEntry(GitFiles.LogOf(at.CommonDir, Heads + b.Name)) } : b).ToList();
            var targets = Targets(locals, facts); var results = new RunCache(cache);
            branches = await ApplyVerdictsAsync(at, branches, targets, results, ct).ConfigureAwait(false);
            worktrees = MakeWorktrees(trees, branches, old, facts);
            // The answer can be in a branch without a verdict. Then wait for the merge test, which comes soon.
            (branches, worktrees) = await SettleDropsAsync(at, branches, worktrees, old.Branches, logs, facts, targets, results, test: !branches.Any(b => b.Merge == MergeState.Checking), ct).ConfigureAwait(false);
            hidden = refs.Snapshots.Select(h => h with { UniqueCommits = facts.Unique.GetValueOrDefault(h.Oid) }).Where(h => h.UniqueCommits > 0).ToList();
            local = locals.Select(l => l.Name).ToList();
        }
        worktrees ??= MakeWorktrees(trees, branches, old, null);
        if (logs is not null) branches = DateByWorktree(branches, worktrees, logs.Births);
        return old with
        {
            RemoteUrl = await RemoteUrlAsync(at, ct).ConfigureAwait(false), RemoteStateAsOf = LastFetch(at, trees, old.RemoteStateAsOf),
            LocalBranches = local, LocalBranchGuessed = guessed, Branches = Attach(branches, worktrees), Worktrees = worktrees, Hidden = hidden
        };
    }

    static List<WorktreeInfo> MakeWorktrees(List<WorktreeFiles> trees, IReadOnlyList<BranchInfo> branches, RepoSnapshot old, RefFacts? facts)
    {
        var tips = branches.ToDictionary(b => b.Name, b => b.Tip, StringComparer.Ordinal);
        var before = old.Worktrees.ToDictionary(w => w.Id, StringComparer.OrdinalIgnoreCase);
        return trees.Select(t =>
        {
            var head = t.HeadOid ?? (t.Branch is null ? "" : tips.GetValueOrDefault(t.Branch, ""));
            var entry = before.GetValueOrDefault(t.Id) is { } o && SameWorktree(o, t) ? o : null; // the same one, also when its folder is gone
            var same = t.Exists ? entry : null;
            return new WorktreeInfo
            {
                Id = t.Id, Path = t.Path, IsMain = t.Id.Length == 0, Branch = t.Branch, Head = head, Exists = t.Exists, Missing = t.Missing, Locked = t.Locked, LockReason = t.LockReason, Operation = t.Operation,
                CreatedAt = t.CreatedAt, CreatedSource = t.CreatedSource, Work = same?.Work, StatusError = same?.StatusError, HasSubmodules = same?.HasSubmodules == true, ModuleWork = same?.ModuleWork ?? [], CodexThreadId = t.CodexThreadId, ClaudeDesktopMark = t.ClaudeDesktopMark,
                DroppedTip = entry?.DroppedTip, DroppedCommits = entry?.DroppedCommits ?? 0, OtherDroppedTips = entry?.OtherDroppedTips ?? [],
                UniqueCommits = t.HeadOid is null ? 0 : facts is not null ? facts.Unique.GetValueOrDefault(t.HeadOid) : before.GetValueOrDefault(t.Id)?.UniqueCommits ?? 0,
            };
        }).ToList();
    }

    /// <summary>
    /// git uses the id again after a removal, and only the creation time tells the two apart. The saved time can differ a little from the time in the files:
    /// the app stores milliseconds, and it remembers the line of the log that gc removes. Then the date comes from the folder.
    /// </summary>
    static bool SameWorktree(WorktreeInfo old, WorktreeFiles now)
    {
        if (now.Id.Length == 0 || old.CreatedAt is not { } a || now.CreatedAt is not { } b) return true;
        return old.CreatedSource == now.CreatedSource ? (b - a).Duration() <= Tolerance
            : !(old.CreatedSource == DateSource.WorktreeFolder && now.CreatedSource == DateSource.Reflog && b - a > Tolerance); // no log can start after its folder
    }
    static readonly TimeSpan Tolerance = TimeSpan.FromSeconds(5);

    /// <summary>A branch without a creation line is as old as its worktree, if the rest of its log does not start earlier.</summary>
    static List<BranchInfo> DateByWorktree(IReadOnlyList<BranchInfo> branches, List<WorktreeInfo> worktrees, Dictionary<string, BranchBirth> births)
    {
        var created = worktrees.Where(w => w is { IsMain: false, Branch: not null, CreatedAt: not null }).DistinctBy(w => w.Branch).ToDictionary(w => w.Branch!, w => w.CreatedAt!.Value, StringComparer.Ordinal);
        return branches.Select(b => b.CreatedAt is null && created.TryGetValue(b.Name, out var t) && !(births.GetValueOrDefault(b.Name)?.FirstEntry < t.AddSeconds(-5))
            ? b with { CreatedAt = t, CreatedSource = DateSource.WorktreeFolder } : b).ToList();
    }

    /// <summary>Connects branches with worktrees.</summary>
    static List<BranchInfo> Attach(IReadOnlyList<BranchInfo> branches, IReadOnlyList<WorktreeInfo> worktrees)
    {
        // A branch can be in two worktrees when the user forced it. One with a folder is more useful.
        var byBranch = worktrees.Where(w => w.Branch is not null).OrderByDescending(w => w.Exists).DistinctBy(w => w.Branch).ToDictionary(w => w.Branch!, StringComparer.Ordinal);
        return branches.Select(b => b.WorktreeId == byBranch.GetValueOrDefault(b.Name)?.Id ? b : b with { WorktreeId = byBranch.GetValueOrDefault(b.Name)?.Id }).ToList();
    }

    static BranchInfo Describe(BranchInfo b, List<LocalBranch> locals, RefFacts facts, BranchBirth? birth, BranchInfo? before)
    {
        var counts = facts.AheadBehind.GetValueOrDefault(b.Name);
        (int Ahead, int Behind) To(string tip) => counts is not null && counts.TryGetValue(tip, out var c) ? c : default;
        b = b with
        {
            Unpushed = facts.Unpushed.GetValueOrDefault(b.Tip), CreatedAt = birth?.At, CreatedSource = birth?.At is null ? DateSource.Unknown : DateSource.Reflog,
            CreatedFrom = birth?.From, FormerNames = birth?.FormerNames ?? []
        };
        // gc removes creation lines. What an earlier scan saw is still true.
        if (b.CreatedAt is null && before is { CreatedAt: not null, CreatedSource: DateSource.Reflog }) b = b with { CreatedAt = before.CreatedAt, CreatedSource = before.CreatedSource, CreatedFrom = before.CreatedFrom, FormerNames = before.FormerNames };
        if (locals.Count == 0) return b with { Merge = MergeState.NotMerged };
        // A local branch is compared with the primary one, other work with the nearest one, and the first of the setting wins. Each can be local, remote or both. A commit in one of them is in the branch, so take the smaller number.
        bool isLocal = locals.Any(l => l.Name == b.Name);
        var near = locals.Take(isLocal ? 1 : locals.Count).Select(l => (l.Name, To: l.Tips.Select(To).OrderBy(c => c.Ahead).ThenByDescending(c => c.Behind).First())).MinBy(x => x.To.Ahead);
        b = b with { Ahead = near.To.Ahead, Behind = near.To.Behind, ComparedWith = near.Name };
        if (isLocal) return b with { Merge = MergeState.Integration };
        if (locals.FirstOrDefault(l => l.Tips.Any(t => counts is not null && To(t).Ahead == 0)) is not { } home) return b with { Merge = MergeState.Checking };
        // After a reset the branch is empty, and only the commits before the reset can be merged
        return facts.Emptied.ContainsKey(b.Name) ? b with { Merge = MergeState.NoCommits } : JudgeContained(b, birth, home.Name);
    }

    static bool IsUnused(BranchBirth? birth) => birth is { At: not null, HadCommits: false, StartsWithForeignWork: false };

    /// <summary>The branch has nothing that the local branch lacks: it is new and empty, or it is merged. "New" needs a creation line.</summary>
    static BranchInfo JudgeContained(BranchInfo b, BranchBirth? birth, string home) => IsUnused(birth)
        ? b with { Merge = MergeState.NoCommits } : b with { Merge = MergeState.Merged, MergedInto = home };

    /// <summary>Two processes, sometimes one more after a reset, and none when no ref and no detached HEAD moved since the last call.</summary>
    async Task<RefFacts> ReadFactsAsync(GitLayout at, RefList refs, List<LocalBranch> locals, IEnumerable<string> detached, RefLogs logs, CancellationToken ct)
    {
        var left = logs.Births.Values.Select(b => b.Trail).Concat(logs.Heads.Values).SelectMany(t => t.Left).Distinct().ToList();
        var loose = detached.Concat(refs.Snapshots.Select(s => s.Oid)).Distinct().Order(StringComparer.Ordinal).ToList();
        var bases = locals.SelectMany(l => l.Tips).Distinct().ToList();
        var shallow = GitFiles.WriteTime(Path.Combine(at.CommonDir, "shallow"))?.UtcTicks;
        // "git fetch origin x" and "git pull" in a clone of a single branch write no ref, but the commit is on the remote
        var fetched = GitFiles.ReadFetched(at.CommonDir).Except(refs.Oids.Where(r => r.Key.StartsWith(Remotes, StringComparison.Ordinal)).Select(r => r.Value)).Take(100).ToList();
        var key = Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes($"{refs.Text}\n{string.Join(' ', loose)}\n{string.Join(' ', bases)}\n{string.Join(' ', left)}\n{string.Join(' ', fetched)}\n{shallow}".AsSpan())));
        var id = PathNorm.Key(at.CommonDir);
        if (_facts.TryGetValue(id, out var known) && known.Key == key) return known;

        var behind = ReadAheadBehindAsync(at, bases, ct);
        var broken = _broken.GetValueOrDefault(id) ?? [];
        var proofs = _fates.TryGetValue(id, out var fates) ? fates.Of.Values.SelectMany(f => f.Proof ?? []).Distinct().ToList() : [];
        Task<(Dictionary<string, int>, Dictionary<string, int>, CommitGraph)> Counts() => ReadCountsAsync(at, refs, bases, loose, [.. left.Concat(proofs).Where(o => !broken.Contains(o))], fetched, ct);
        (Dictionary<string, int>, Dictionary<string, int>, CommitGraph) counts;
        try { counts = await Counts().ConfigureAwait(false); }
        catch (GitFailedException) when (left.Count > 0)
        {
            // gc can have deleted a part of the commits that no ref has. They must not stop the scan of all others. When the refs alone fail too, the logs are not the reason.
            await ReadCountsAsync(at, refs, bases, loose, [], fetched, ct).ConfigureAwait(false);
            _broken[id] = broken = [.. broken, .. await FindBrokenAsync(at, bases, [.. left.Concat(proofs).Distinct()], ct).ConfigureAwait(false)];
            counts = await Counts().ConfigureAwait(false);
        }
        var (unpushed, unique, graph) = counts;
        var gone = graph.From(left);
        var ahead = await behind.ConfigureAwait(false);
        var emptied = await FindEmptiedAsync(at, refs, locals, bases, logs, ahead, gone, graph, broken, ct).ConfigureAwait(false);
        return _facts[id] = new(key, ahead, unpushed, unique, [.. loose, .. fetched], gone, emptied, proofs.Where(p => broken.Contains(p) || graph.Has(p)).ToHashSet(StringComparer.Ordinal));
    }

    /// <summary>The ids that git cannot walk. It divides the list again and again, so that one bad commit in a long log costs only some processes, and only once.</summary>
    async Task<List<string>> FindBrokenAsync(GitLayout at, List<string> bases, List<string> oids, CancellationToken ct)
    {
        int limit = 60;
        async Task<List<string>> In(List<string> part)
        {
            var r = await _git.RunAsync(WorkDir(at), ["rev-list", "--quiet", "--ignore-missing", "--stdin", "--not", .. bases, "--"], string.Concat(part.Select(o => o + "\n")), ct: ct).ConfigureAwait(false);
            if (r.Ok) return [];
            if (part.Count == 1 || --limit < 0) return part;
            var half = await In(part[..(part.Count / 2)]).ConfigureAwait(false);
            return [.. half, .. await In(part[(part.Count / 2)..]).ConfigureAwait(false)];
        }
        return await In(oids).ConfigureAwait(false);
    }

    /// <summary>
    /// The branches that have no commit of their own any more, because they moved after their last commit. Such a branch was not merged, only its old
    /// commits can be. A process is needed only when a remote has the old commit, and the log of the branch has commits.
    /// </summary>
    async Task<Dictionary<string, string>> FindEmptiedAsync(GitLayout at, RefList refs, List<LocalBranch> locals, List<string> bases, RefLogs logs, Dictionary<string, Dictionary<string, (int Ahead, int Behind)>> ahead,
        Dictionary<string, GraphCommit> gone, CommitGraph graph, HashSet<string> broken, CancellationToken ct)
    {
        var moved = logs.Births.Where(b => ahead.GetValueOrDefault(b.Key)?.Values.Any(c => c.Ahead == 0) == true && locals.All(l => l.Name != b.Key))
            .Select(b => (b.Key, Left: b.Value.Trail.Left.Skip(b.Value.Trail.Since).Reverse().Where(o => !logs.Commits.IsForeign(o)).Distinct().ToList())).Where(b => b.Left.Count > 0).ToList();
        if (moved.Count == 0) return [];
        var inLocal = graph.Reach(bases); bool hasRemote = HasRemote(at, refs);
        // Without a remote the graph has all commits that are on no local branch
        var others = moved.Where(b => !IsUnused(logs.Births[b.Key])).SelectMany(b => b.Left.TakeWhile(o => !gone.ContainsKey(o))).Where(o => !inLocal.Contains(o) && !broken.Contains(o)).ToHashSet(StringComparer.Ordinal);
        var open = others.Where(graph.Knows).ToHashSet(StringComparer.Ordinal);
        if (hasRemote && others.Where(o => !open.Contains(o)).ToList() is { Count: > 0 } ask) open.UnionWith((await _git.ReadAsync(WorkDir(at), ["rev-list", "--ignore-missing", "--stdin", "--not", .. bases, "--"], string.Concat(ask.Select(o => o + "\n")), ct: ct).ConfigureAwait(false)).Split('\n'));
        return moved.Select(b => (b.Key, Tip: b.Left.FirstOrDefault(o => gone.ContainsKey(o) || broken.Contains(o) || open.Contains(o)))).Where(b => b.Tip is not null).ToDictionary(b => b.Key, b => b.Tip!, StringComparer.Ordinal);
    }

    async Task<Dictionary<string, Dictionary<string, (int, int)>>> ReadAheadBehindAsync(GitLayout at, List<string> bases, CancellationToken ct)
    {
        var res = new Dictionary<string, Dictionary<string, (int, int)>>(StringComparer.Ordinal);
        if (bases.Count == 0) return res;
        // Object ids, not names: a name that does not exist makes the whole command fail
        var o = await _git.ReadAsync(WorkDir(at), ["for-each-ref", "--format=%(refname)" + string.Concat(bases.Select(b => "%00%(ahead-behind:" + b + ")")), "refs/heads"], ct: ct).ConfigureAwait(false);
        foreach (var line in o.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var f = line.Split('\0');
            var counts = new Dictionary<string, (int, int)>(StringComparer.Ordinal);
            for (int i = 0; i < bases.Count && i + 1 < f.Length; i++)
                if (f[i + 1].Split(' ') is [var a, var b] && int.TryParse(a, CultureInfo.InvariantCulture, out int ahead) && int.TryParse(b, CultureInfo.InvariantCulture, out int back)) counts[bases[i]] = (ahead, back);
            res[f[0][Heads.Length..]] = counts;
        }
        return res;
    }

    /// <summary>
    /// Unpushed commits per branch tip, commits of detached HEADs and snapshots that no branch, remote or tag has, and what is left of the graph after that.
    /// One rev-list, then the counting in memory: one process per branch took minutes.
    /// </summary>
    /// <param name="left">Other commits for the graph, for example the old ids of the logs.</param>
    async Task<(Dictionary<string, int> Unpushed, Dictionary<string, int> Unique, CommitGraph Graph)> ReadCountsAsync(GitLayout at, RefList refs, List<string> bases, List<string> loose, List<string> left, List<string> fetched, CancellationToken ct)
    {
        var tips = refs.Branches.Select(b => b.Tip).ToList();
        if (tips.Count == 0 && loose.Count == 0 && left.Count == 0) return ([], [], new(""));
        // Without a remote nothing is pushed. Then only the commits that are on no local branch are of interest.
        string[] exclude = HasRemote(at, refs) ? ["--remotes"] : [.. bases];
        var o = await _git.ReadAsync(WorkDir(at), ["rev-list", "--parents", "--timestamp", "--ignore-missing", "--stdin", "--branches", "--tags", "--not", .. exclude, "--"], string.Concat(loose.Concat(left).Concat(fetched.Select(f => "^" + f)).Select(l => l + "\n")), ct: ct).ConfigureAwait(false);
        var graph = new CommitGraph(o);
        var unpushed = tips.Distinct().ToDictionary(t => t, t => graph.Count(t), StringComparer.Ordinal);
        graph.Remove(tips.Concat(refs.Oids.Where(r => r.Key.StartsWith("refs/tags/", StringComparison.Ordinal)).Select(r => r.Value)));
        var unique = loose.ToDictionary(l => l, l => graph.Count(l), StringComparer.Ordinal);
        graph.Remove(loose);
        return (unpushed, unique, graph);
    }

    static bool HasRemote(GitLayout at, RefList refs) => refs.Oids.Keys.Any(r => r.StartsWith(Remotes, StringComparison.Ordinal)) || GitFiles.RemoteUrl(at.CommonDir, out _) is not null;

    /// <param name="At">Commit time in seconds.</param>
    sealed record GraphCommit(long At, string[] Parents);

    /// <summary>The answer of "rev-list --parents --timestamp" with numbers in place of object ids.</summary>
    sealed class CommitGraph
    {
        readonly Dictionary<string, int> _index = new(StringComparer.Ordinal);
        readonly List<GraphCommit> _commits = [];
        readonly int[] _seen;
        readonly Stack<int> _todo = new();
        int _walk;
        const int Removed = int.MaxValue;

        public CommitGraph(string text)
        {
            foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var x = line.Split(' ');
                if (_index.TryAdd(x[1], _commits.Count)) _commits.Add(new(long.TryParse(x[0], CultureInfo.InvariantCulture, out var at) ? at : 0, x[2..]));
            }
            _seen = new int[_commits.Count];
        }

        public int Count(string tip) => Walk([tip], ++_walk);
        public void Remove(IEnumerable<string> tips) => Walk(tips, Removed);
        public bool Knows(string oid) => _index.ContainsKey(oid);
        /// <summary>It is there and was not removed.</summary>
        public bool Has(string oid) => _index.TryGetValue(oid, out int i) && _seen[i] != Removed;

        /// <summary>The commits that these ones lead to, without the removed ones.</summary>
        public Dictionary<string, GraphCommit> From(IEnumerable<string> tips) => Collect(tips, i => _seen[i] != Removed);
        /// <summary>The same with the removed ones.</summary>
        public HashSet<string> Reach(IEnumerable<string> tips) => [.. Collect(tips, _ => true).Keys];

        Dictionary<string, GraphCommit> Collect(IEnumerable<string> tips, Func<int, bool> counts)
        {
            var res = new Dictionary<string, GraphCommit>(StringComparer.Ordinal);
            var todo = new Stack<string>(tips);
            while (todo.TryPop(out var oid))
                if (_index.TryGetValue(oid, out int i) && counts(i) && res.TryAdd(oid, _commits[i])) foreach (var p in _commits[i].Parents) todo.Push(p);
            return res;
        }

        int Walk(IEnumerable<string> tips, int mark)
        {
            int n = 0;
            void Visit(string oid) { if (_index.TryGetValue(oid, out int i) && _seen[i] != mark && _seen[i] != Removed) { _seen[i] = mark; n++; _todo.Push(i); } }
            foreach (var t in tips) Visit(t);
            while (_todo.TryPop(out int c)) foreach (var p in _commits[c].Parents) Visit(p);
            return n;
        }
    }

    /// <param name="Heads">Id of a worktree to the commits that its HEAD left while it was detached.</param>
    sealed record RefLogs(Dictionary<string, BranchBirth> Births, Dictionary<string, Trail> Heads, RepoLogs Commits);

    /// <summary>The logs of all branches and HEADs. Only the reftable format needs a process for them.</summary>
    /// <param name="trees">The id of each worktree, and if its HEAD is detached.</param>
    async Task<RefLogs> ReadLogsAsync(GitLayout at, List<BranchInfo> branches, IEnumerable<(string Id, bool Detached)> trees, CancellationToken ct)
    {
        var all = new RepoLogs(at.CommonDir);
        string Dir(string id) => id.Length == 0 ? at.CommonDir : Path.Combine(at.CommonDir, "worktrees", id);
        var detached = trees.ToDictionary(t => t.Id, t => t.Detached && !GitFiles.RebasesBranch(Dir(t.Id)), StringComparer.OrdinalIgnoreCase);
        static string HeadOf(string id) => id.Length == 0 ? "main-worktree/HEAD" : "worktrees/" + id + "/HEAD";
        var table = at.IsReftable ? await ReadTableLogsAsync(at, detached.Keys.Select(HeadOf), ct).ConfigureAwait(false) : null;
        var births = branches.ToDictionary(b => b.Name, b => GitFiles.BirthOf(b.Name, table is null ? GitFiles.ReadBranchLog(at.CommonDir, b.Name) : table.GetValueOrDefault(b.Name, []), all), StringComparer.Ordinal);
        var names = branches.Select(b => b.Name).ToHashSet(StringComparer.Ordinal);
        var heads = detached.ToDictionary(t => t.Key, t => all.OfHead(table is null ? GitFiles.ReadReflog(Path.Combine(Dir(t.Key), "logs", "HEAD")) : table.GetValueOrDefault(HeadOf(t.Key), []), t.Value, names.Contains), StringComparer.OrdinalIgnoreCase);
        return new(births, heads, all);
    }

    async Task<Dictionary<string, List<ReflogEntry>>> ReadTableLogsAsync(GitLayout at, IEnumerable<string> heads, CancellationToken ct)
    {
        var logs = new Dictionary<string, List<ReflogEntry>>(StringComparer.Ordinal);
        var r = await _git.RunAsync(WorkDir(at), ["log", "-g", "--date=unix", "--ignore-missing", "--format=%gD%x00%gs%x00%H%x00%ge", "--branches", .. heads, "--"], ct: ct).ConfigureAwait(false);
        foreach (var line in r.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries).Reverse()) // now oldest first
        {
            var f = line.Split('\0'); int i = f[0].LastIndexOf("@{", StringComparison.Ordinal);
            if (f.Length != 4 || i <= 0 || GitFiles.Unix(f[0][(i + 2)..^1]) is not { } t) continue;
            var name = f[0][..i]; if (name.StartsWith(Heads, StringComparison.Ordinal)) name = name[Heads.Length..];
            if (!logs.TryGetValue(name, out var log)) logs[name] = log = [];
            // git does not print the old id here, so the text of the oldest line must tell whether it is the creation
            bool creation = f[1].StartsWith("branch: Created from", StringComparison.Ordinal) || f[1].StartsWith("commit (initial)", StringComparison.Ordinal) || f[1].StartsWith("clone:", StringComparison.Ordinal) || f[1].EndsWith("storing head", StringComparison.Ordinal);
            log.Add(new(log.Count > 0 ? log[^1].NewOid : creation ? "0" : "", f[2], t, f[1], f[3]));
        }
        return logs;
    }

    /// <summary>Branches, creation times and worktrees of a repository that git refuses to read. The merge state stays unknown.</summary>
    static RepoSnapshot ReadFromFiles(RepoConfig repo, RepoSnapshot snapshot, GitLayout at, string error)
    {
        var refs = RefsFromFiles(at);
        var trees = GitFiles.ReadWorktrees(at); var logs = new RepoLogs(at.CommonDir);
        var (locals, guessed) = LocalBranchesOf(repo.LocalBranches, refs, snapshot, trees.FirstOrDefault(t => t.Id.Length == 0)?.Branch);
        var branches = refs.Branches.Select(b =>
        {
            var birth = GitFiles.BirthOf(b.Name, GitFiles.ReadBranchLog(at.CommonDir, b.Name), logs);
            b = b with { CreatedAt = birth.At, CreatedSource = birth.At is null ? DateSource.Unknown : DateSource.Reflog, CreatedFrom = birth.From, FormerNames = birth.FormerNames, Merge = MergeState.Checking };
            if (locals.Any(l => l.Name == b.Name)) return b with { Merge = MergeState.Integration };
            // Without the history only equal tips can be judged
            return !birth.Trail.Left.Skip(birth.Trail.Since).Any(logs.Made.Contains) && locals.FirstOrDefault(l => l.Tips.Contains(b.Tip)) is { } home ? JudgeContained(b, birth, home.Name) : b;
        }).ToList();
        var worktrees = MakeWorktrees(trees, branches, snapshot with { Worktrees = [] }, null);
        return snapshot with
        {
            State = RepoState.DubiousOwnership, Error = error, LocalBranches = locals.Select(l => l.Name).ToList(), LocalBranchGuessed = guessed, Branches = Attach(branches, worktrees), Worktrees = worktrees, Hidden = [],
            RemoteUrl = GitFiles.RemoteUrl(at.CommonDir, out _), RemoteStateAsOf = LastFetch(at, trees, snapshot.RemoteStateAsOf),
            Stashes = GitFiles.ReadReflog(Path.Combine(at.CommonDir, "logs", "refs", "stash")).AsEnumerable().Reverse().Select((e, i) => Stash(i, e.NewOid, e.At, e.Message)).ToList()
        };
    }
}
