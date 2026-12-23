using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using AgentRepos.Core.Model;

namespace AgentRepos.Core.Git;

/// <summary>
/// Finds branches whose work is in the base already, including squash and rebase merges, without a write to the repository.
/// The steps: patch-identical commits, then a trial merge into the tip of the base, then trial merges into
/// earlier base commits, because a later change of the same lines hides a squash merge from the first trial.
/// </summary>
internal sealed class MergeDetector(GitRunner git, string scratchFolder)
{
    /// <summary>The first step compares each commit. Above this limit only the trial merges run.</summary>
    internal const int MaxCherryCommits = 200;
    /// <summary>Above this number of files only the tip of the base is tried.</summary>
    const int MaxFiles = 5000;
    const int MaxCandidates = 20, MaxBaseCommits = 5000;
    const char Rec = (char)1;
    static readonly TimeSpan StepTimeout = TimeSpan.FromMinutes(1), MergeTimeout = TimeSpan.FromMinutes(5);

    // ---------- the commit in a verdict ----------

    /// <summary>
    /// In the cache, MergedCommit always names a commit of the local branch that has the work. When the exact squash commit is not
    /// known, it is the tip of that time with this mark. As long as the commit is in the local branch, the verdict is valid.
    /// </summary>
    const char TipMark = '~';
    static string Tip(string baseOid) => TipMark + baseOid;
    public static string? ProofOf(MergeVerdict v) => v.MergedCommit?.TrimStart(TipMark);
    public static string? ExactCommitOf(MergeVerdict v) => v.MergedCommit is { Length: > 0 } c && c[0] != TipMark ? c : null;

    // ---------- results of earlier runs ----------

    /// <summary>An unmerged branch stays unmerged while the base gets only commits that touch none of its files.</summary>
    sealed record Open(string Base, HashSet<int> Files, MergeVerdict Verdict);
    readonly ConcurrentDictionary<string, Open[]> _open = new(StringComparer.Ordinal);

    void Remember(string key, Open result) =>
        // One entry per base is needed. More than four local branches are not usual.
        _open.AddOrUpdate(key, _ => [result], (_, old) => [result, .. old.Where(o => o.Base != result.Base).Take(3)]);

    /// <summary>Tests that failed or took too long, with the time. On a busy computer that can happen to each branch, so the cache must not have the result.</summary>
    readonly ConcurrentDictionary<string, DateTime> _failed = new(StringComparer.Ordinal);
    static readonly TimeSpan RetryAfter = TimeSpan.FromHours(1);
    static readonly MergeVerdict Unknown = new(MergeState.NotMerged, null, null);

    /// <summary>Drops the results of commits that are not the tip of a branch any more.</summary>
    public void KeepOnly(string commonDir, IEnumerable<string> tips)
    {
        var keep = tips.Select(t => commonDir + "|" + t).ToHashSet(StringComparer.Ordinal);
        foreach (var k in _open.Keys) if (k.StartsWith(commonDir + "|", StringComparison.Ordinal) && !keep.Contains(k)) _open.TryRemove(k, out _);
        foreach (var (k, time) in _failed) if (DateTime.UtcNow - time > RetryAfter) _failed.TryRemove(k, out _);
    }

    /// <summary>Files are compared by the hash of their path (FNV-1a). It is stored, so it must be the same in each run. A false match only leads to a test that was not necessary.</summary>
    static int Hash(ReadOnlySpan<char> path) { uint h = 2166136261; foreach (var c in path) h = unchecked((h ^ c) * 16777619); return (int)h; }
    static string? Pack(HashSet<int> files) => files.Count > MaxFiles ? null : Convert.ToBase64String(MemoryMarshal.AsBytes(files.ToArray().AsSpan()));
    /// <summary>The changed files of a branch from <see cref="MergeVerdict.Basis"/>.</summary>
    public static HashSet<int>? FilesOf(MergeVerdict? v) => v?.Basis is { } text ? [.. MemoryMarshal.Cast<byte, int>(Convert.FromBase64String(text))] : null;
    MergeVerdict NotMerged(string key, string baseOid, HashSet<int> files, bool conflicts)
    {
        var not = new MergeVerdict(MergeState.NotMerged, null, conflicts, Pack(files));
        Remember(key, new(baseOid, files, not));
        return not;
    }

    /// <param name="Files">Hashes of the files that the commit changed against its first parent.</param>
    sealed record BaseCommit(string Commit, string Tree, HashSet<int> Files);

    /// <param name="workDir">Folder in which git finds the repository.</param>
    /// <param name="baseOid">Commit id of the local branch.</param>
    /// <param name="tips">Commits that are not in the base, with the number of commits that the base lacks.</param>
    /// <param name="before">The stored verdict of a tip that was not merged into an earlier base, see <see cref="IMergeCache.GetOpenBefore"/>.</param>
    /// <param name="report">Called for each tip as soon as its result is known, from any thread. False = the test failed, do not store the verdict.</param>
    public async Task DetectAsync(string workDir, string commonDir, string baseOid, IReadOnlyList<(string Tip, int Ahead)> tips, Func<string, (string BaseTip, MergeVerdict Verdict)?> before, Action<string, MergeVerdict, bool> report, CancellationToken ct)
    {
        if (tips.Count == 0) return;
        string Key(string tip) => commonDir + "|" + tip;
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = GitRunner.MaxBackground, CancellationToken = ct };
        List<BaseCommit>? baseLog = null;
        void Fail(string tip) { _failed[Key(tip) + "|" + baseOid] = DateTime.UtcNow; report(tip, Unknown, false); }
        var again = tips.ToLookup(t => _failed.TryGetValue(Key(t.Tip) + "|" + baseOid, out var time) && DateTime.UtcNow - time < RetryAfter);
        foreach (var t in again[true]) report(t.Tip, Unknown, false);
        tips = again[false].ToList();

        // 0. Branches that are not touched by what is new in the base.
        foreach (var t in tips) if (!_open.ContainsKey(Key(t.Tip)) && before(t.Tip) is { } b && FilesOf(b.Verdict) is { } files) Remember(Key(t.Tip), new(b.BaseTip, files, b.Verdict));
        if (tips.Any(t => _open.ContainsKey(Key(t.Tip))))
        {
            baseLog = await ReadBaseLogAsync(workDir, baseOid, ct).ConfigureAwait(false);
            var position = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < baseLog.Count; i++) position[baseLog[i].Commit] = i;
            var rest = new List<(string, int)>();
            foreach (var t in tips)
            {
                var same = _open.GetValueOrDefault(Key(t.Tip))?.FirstOrDefault(o => position.TryGetValue(o.Base, out int at) && !baseLog.Take(at).Any(c => c.Files.Overlaps(o.Files)));
                if (same is null) { rest.Add(t); continue; }
                Remember(Key(t.Tip), same with { Base = baseOid });
                report(t.Tip, same.Verdict, true);
            }
            tips = rest;
        }

        // 1. Per branch: patch-equivalence of its commits, then the files that it changed since the merge base.
        // Test = the commit for the trial merges, usually the tip.
        bool shallow = File.Exists(Path.Combine(commonDir, "shallow"));
        var open = new ConcurrentBag<(string Tip, string Test, HashSet<int> Files)>();
        await Parallel.ForEachAsync(tips, parallel, async (t, c) =>
        {
            try
            {
                if (t.Ahead <= MaxCherryCommits)
                {
                    var all = await HasAllPatchesAsync(workDir, baseOid, t.Tip, c).ConfigureAwait(false);
                    if (all is null) { Fail(t.Tip); return; } // the branch or its objects are gone
                    if (all == true) { report(t.Tip, new(MergeState.MergedByRebase, Tip(baseOid), null), true); return; }
                }
                var (files, unrelated) = await ChangedFilesAsync(workDir, baseOid, t.Tip, c).ConfigureAwait(false);
                if (unrelated && !shallow) // else the common commit can be in the part of the history that is not here
                {
                    var none = new MergeVerdict(MergeState.Unrelated, null, null);
                    Remember(Key(t.Tip), new(baseOid, [], none));
                    report(t.Tip, none, true);
                    return;
                }
                if (files is null) { Fail(t.Tip); return; }
                if (files.Count > 0) { open.Add((t.Tip, t.Tip, files)); return; }

                // The branch equals the base at the last common commit. Either it undid its own changes, and then the commits are still only here,
                // or the base was merged into the branch after it had got the work: then test the last own commit in place of the merge.
                string[] ownCommits = ["rev-list", "--max-count=1", "--topo-order", "--no-merges", "--full-history", t.Tip, "^" + baseOid];
                var last = await StepAsync(workDir, [.. ownCommits, "--", ":/"], c).ConfigureAwait(false);
                if (last is not { Ok: true }) { Fail(t.Tip); return; }
                var own = last.Out.Trim();
                if (own.Length == 0) { report(t.Tip, new(MergeState.MergedBySquash, Tip(baseOid), null), true); return; } // only merges of the base and empty commits
                if (own != t.Tip && await ChangedFilesAsync(workDir, baseOid, own, c).ConfigureAwait(false) is { Files: { Count: > 0 } changed })
                {
                    var others = await StepAsync(workDir, [.. ownCommits, "^" + own, "--", ":/"], c).ConfigureAwait(false);
                    if (others is { Ok: true, Out.Length: 0 }) { open.Add((t.Tip, own, changed)); return; }
                }
                report(t.Tip, NotMerged(Key(t.Tip), baseOid, [], false), true);
            }
            catch (Exception x) when (x is GitMissingException or DirectoryNotFoundException) { report(t.Tip, Unknown, false); }
        }).ConfigureAwait(false);
        if (open.IsEmpty) return;
        // Without the protection of step 3 only the comparison of commits is possible
        if (!git.CanProtect(commonDir)) { foreach (var o in open) Fail(o.Tip); return; }

        // 2. Base commits that touched ALL files of a branch: only those can be its squash merge. One log for all branches.
        baseLog ??= await ReadBaseLogAsync(workDir, baseOid, ct).ConfigureAwait(false);
        var byFile = new Dictionary<int, List<int>>();
        var wanted = open.SelectMany(o => o.Files).ToHashSet();
        for (int i = 0; i < baseLog.Count; i++) foreach (var f in baseLog[i].Files) if (wanted.Contains(f)) (byFile.TryGetValue(f, out var l) ? l : byFile[f] = []).Add(i);
        var plan = open.Select(o => (o.Tip, o.Test, o.Files, Candidates: Candidates(o.Files, baseLog, byFile))).ToList();

        // 3. All merges in a few processes. merge-tree writes trees and blobs: they go to a folder of the app. It also updates the
        // write time of objects that exist already in the repository, so it must run without the right to write there.
        var scratch = Path.Combine(scratchFolder, "merge-" + Guid.NewGuid().ToString("N")[..12]);
        CleanUp();
        Directory.CreateDirectory(scratchFolder);
        LowIntegrityProcess.CreateWritableFolder(scratch);
        try
        {
            // An empty repository with the objects of the real one, without its configuration and attributes: a merge driver must not start, and without it the merge would fail
            foreach (var folder in (string[])["objects", "refs"]) Directory.CreateDirectory(Path.Combine(scratch, folder));
            File.WriteAllText(Path.Combine(scratch, "HEAD"), "ref: refs/heads/none\n");
            File.WriteAllText(Path.Combine(scratch, "config"), baseOid.Length == 40 ? "[core]\n\trepositoryformatversion = 0\n\tbare = true\n" : "[core]\n\trepositoryformatversion = 1\n\tbare = true\n[extensions]\n\tobjectformat = sha256\n");
            if (shallow) File.Copy(Path.Combine(commonDir, "shallow"), Path.Combine(scratch, "shallow"));
            var env = new Dictionary<string, string>
            {
                ["GIT_DIR"] = scratch, ["GIT_ATTR_NOSYSTEM"] = "1", ["GIT_CONFIG_COUNT"] = "2",
                ["GIT_ATTR_SOURCE"] = baseOid.Length == 40 ? "4b825dc642cb6eb9a060e54bf8d69288fbee4904" : "6ef19b41225c5369f1c104d45d8d85efa9b057b53b14b4b9b939dd74decc5321", // an empty tree
                ["GIT_CONFIG_KEY_0"] = "core.attributesFile", ["GIT_CONFIG_VALUE_0"] = "", ["GIT_CONFIG_KEY_1"] = "merge.default", ["GIT_CONFIG_VALUE_1"] = "text",
                ["GIT_ALTERNATE_OBJECT_DIRECTORIES"] = '"' + Path.Combine(commonDir, "objects").Replace('\\', '/') + '"', // quoted: ';' is the separator on Windows
            };
            int size = Math.Max(4, (plan.Count + GitRunner.MaxBackground - 1) / GitRunner.MaxBackground);
            await Parallel.ForEachAsync(plan.Chunk(size), parallel, async (part, c) =>
            {
                var pairs = part.SelectMany(b => b.Candidates.Select(i => (baseLog[i].Commit, b.Test)).Prepend((baseOid, b.Test))).ToList();
                var merges = await MergeTreesAsync(scratch, env, pairs, c).ConfigureAwait(false);
                int at = 0;
                foreach (var b in part)
                {
                    var tip = merges[at]; var found = merges.GetRange(at + 1, b.Candidates.Count);
                    at += 1 + b.Candidates.Count;
                    // Oldest first: a later commit that touched the same files has the content too, but it is not the merge
                    string? commit = null;
                    for (int k = found.Count - 1; k >= 0 && commit is null; k--)
                    {
                        var candidate = baseLog[b.Candidates[k]];
                        if (found[k] is { Ok: true, Clean: true } m && m.Tree == candidate.Tree && await IsAfterForkAsync(workDir, baseOid, b.Test, candidate.Commit, c).ConfigureAwait(false)) commit = candidate.Commit;
                    }
                    if (tip is { Ok: true, Clean: true } && tip.Tree == baseLog[0].Tree) { report(b.Tip, new(MergeState.MergedBySquash, commit ?? Tip(baseOid), null), true); continue; }
                    if (commit is not null) { report(b.Tip, new(MergeState.MergedEarlier, commit, null), true); continue; }
                    if (tip.Ok) report(b.Tip, NotMerged(Key(b.Tip), baseOid, b.Files, !tip.Clean), true); else Fail(b.Tip);
                }
            }).ConfigureAwait(false);
        }
        finally { Delete(scratch); }
    }

    static List<int> Candidates(HashSet<int> files, List<BaseCommit> baseLog, Dictionary<int, List<int>> byFile)
    {
        if (files.Count is 0 or > MaxFiles) return [];
        List<int>? rare = null;
        foreach (var f in files) { if (!byFile.TryGetValue(f, out var l)) return []; if (rare is null || l.Count < rare.Count) rare = l; }
        return rare!.Where(i => files.IsSubsetOf(baseLog[i].Files)).Take(MaxCandidates).ToList();
    }

    /// <summary>Null: the step took too long.</summary>
    async Task<GitResult?> StepAsync(string workDir, string[] args, CancellationToken ct, string? stdin = null)
    {
        try { return await git.RunAsync(workDir, args, stdin, background: true, timeout: StepTimeout, ct: ct).ConfigureAwait(false); } catch (TimeoutException) { return null; }
    }

    /// <summary>
    /// Only a commit of the base after the last common one can be the merge of a branch. A branch that undoes its last commits equals an older commit,
    /// and that proves nothing.
    /// </summary>
    async Task<bool> IsAfterForkAsync(string workDir, string baseOid, string tip, string commit, CancellationToken ct)
    {
        if (await IsAncestorAsync(workDir, commit, tip, ct).ConfigureAwait(false) != false) return false;
        if (await StepAsync(workDir, ["merge-base", "--all", baseOid, tip], ct).ConfigureAwait(false) is not { Ok: true } forks) return false;
        foreach (var f in forks.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries)) if (await IsAncestorAsync(workDir, f, commit, ct).ConfigureAwait(false) != true) return false;
        return true;
    }

    /// <summary>Files that differ between the last common commit and the tip. Null: git failed, or there is no common commit.</summary>
    async Task<(HashSet<int>? Files, bool Unrelated)> ChangedFilesAsync(string workDir, string baseOid, string tip, CancellationToken ct)
    {
        string[] diff = ["diff-tree", "-r", "-z", "--name-only", "--no-renames"];
        var d = await StepAsync(workDir, [.. diff, "--merge-base", baseOid, tip], ct).ConfigureAwait(false);
        if (d is { Ok: false })
        {
            // 128 for "no merge base found" and for "multiple merge bases found" (criss-cross merges): in the second case take the first one.
            var mb = await StepAsync(workDir, ["merge-base", baseOid, tip], ct).ConfigureAwait(false);
            if (mb is { ExitCode: 1, Out.Length: 0 }) return (null, true);
            d = mb is { Ok: true } ? await StepAsync(workDir, [.. diff, mb.Out.Trim(), tip], ct).ConfigureAwait(false) : mb;
        }
        return (d is { Ok: true } ? [.. d.Out.Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(f => Hash(f))] : null, false);
    }

    /// <summary>
    /// Each commit of the branch has a commit with the same patch in the base (rebase or cherry-pick). Null: git failed.
    /// "git cherry" is not enough. It does not name merge commits, which a rebase drops together with the changes in them, and it does not see white space.
    /// </summary>
    async Task<bool?> HasAllPatchesAsync(string workDir, string baseOid, string tip, CancellationToken ct)
    {
        var r = await StepAsync(workDir, ["rev-list", "--left-right", "--cherry-mark", "--parents", baseOid + "..." + tip], ct).ConfigureAwait(false);
        if (r is not { Ok: true }) return r is null ? false : null;
        var all = new Dictionary<string, (bool Same, string[] Parents)>(StringComparer.Ordinal); // "=" stands for both sides
        foreach (var l in r.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries)) if (l[1..].Split(' ') is [var oid, .. var parents]) all[oid] = (l[0] == '=', parents);
        var own = new HashSet<string>(StringComparer.Ordinal); var todo = new Stack<string>([tip]);
        while (todo.TryPop(out var c))
            if (all.TryGetValue(c, out var x) && own.Add(c)) { if (!x.Same) return false; foreach (var p in x.Parents) todo.Push(p); }
        if (own.Count == 0) return false;
        var patches = await StepAsync(workDir, ["diff-tree", "--stdin", "-p", "--root", "--no-renames", "--full-index", "--no-ext-diff", "--no-textconv"], ct, string.Concat(all.Where(c => c.Value.Same).Select(c => c.Key + "\n"))).ConfigureAwait(false);
        var ids = patches is { Ok: true } ? await StepAsync(workDir, ["patch-id", "--verbatim"], ct, patches.Out).ConfigureAwait(false) : null;
        if (ids is not { Ok: true }) return false;
        var id = ids.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split(' ')).ToDictionary(l => l[1], l => l[0], StringComparer.Ordinal); // "patch commit"
        var there = id.Where(c => !own.Contains(c.Key)).Select(c => c.Value).ToHashSet(StringComparer.Ordinal);
        return own.All(c => id.TryGetValue(c, out var x) && there.Contains(x));
    }

    async Task<bool?> IsAncestorAsync(string workDir, string commit, string of, CancellationToken ct) =>
        (await StepAsync(workDir, ["merge-base", "--is-ancestor", commit, of], ct).ConfigureAwait(false))?.ExitCode switch { 0 => true, 1 => false, _ => null };

    async Task<List<BaseCommit>> ReadBaseLogAsync(string workDir, string baseOid, CancellationToken ct)
    {
        // First-parent: a squash merge is one commit on the base's own line; -m also lists what a true merge brought in.
        var o = await git.ReadAsync(workDir, ["log", "--first-parent", "-m", "--max-count=" + MaxBaseCommits, "--no-renames", "--name-only", "-z", "--format=%x01%H %T", baseOid, "--"], background: true, ct: ct).ConfigureAwait(false);
        var list = new List<BaseCommit>();
        var all = o.AsSpan();
        foreach (var record in all.Split(Rec))
        {
            // "<commit> <tree>\0[\n]file\0file\0..."
            var rec = all[record];
            BaseCommit? c = null;
            foreach (var part in rec.Split('\0'))
            {
                var p = rec[part].TrimStart('\n');
                if (c is not null) { if (p.Length > 0) c.Files.Add(Hash(p)); continue; }
                int sp = p.IndexOf(' '); if (sp < 0) break;
                list.Add(c = new(p[..sp].ToString(), p[(sp + 1)..].Trim().ToString(), []));
            }
        }
        return list;
    }

    /// <summary>git merge-tree --stdin: one "ours SP theirs" line in, one record out per line.</summary>
    async Task<List<(bool Ok, bool Clean, string Tree)>> MergeTreesAsync(string workDir, IReadOnlyDictionary<string, string> env, IReadOnlyList<(string Ours, string Theirs)> pairs, CancellationToken ct)
    {
        var list = new List<(bool, bool, string)>(pairs.Count);
        int start = 0; bool slow = false;
        while (start < pairs.Count)
        {
            // After a timeout one by one, so that one bad pair does not hide the others
            var input = string.Concat(pairs.Skip(start).Take(slow ? 1 : int.MaxValue).Select(p => p.Ours + " " + p.Theirs + "\n"));
            // --name-only --no-messages: record = "1|0" NUL tree NUL { conflicted-path NUL } NUL
            GitResult r;
            try { r = await git.RunAsync(workDir, ["merge-tree", "--write-tree", "--stdin", "--name-only", "--no-messages"], input, env, true, slow ? StepTimeout : MergeTimeout, lowIntegrity: true, ct).ConfigureAwait(false); }
            catch (TimeoutException) { if (slow) { list.Add((false, false, "")); start++; } slow = true; continue; }
            int done = Parse(r.Out, list);
            start += done;
            if (start < pairs.Count && (!slow || done == 0)) { list.Add((false, false, "")); start++; } // git died on this pair (unrelated histories or a bad object): skip it and go on
        }
        return list;
    }

    private static int Parse(string s, List<(bool, bool, string)> list)
    {
        int n = 0, i = 0;
        while (i < s.Length)
        {
            int a = s.IndexOf('\0', i); if (a < 0) break;
            int b = s.IndexOf('\0', a + 1); if (b < 0) break;
            bool clean = s[i] == '1';
            var tree = s[(a + 1)..b];
            i = b + 1;
            while (i < s.Length && s[i] != '\0') { int e = s.IndexOf('\0', i); if (e < 0) return n; i = e + 1; } // conflicted paths
            i++; // the empty field that ends the record
            list.Add((true, clean, tree)); n++;
        }
        return n;
    }

    // ---------- scratch folder ----------

    int _cleaned;
    /// <summary>Removes what a crash left behind.</summary>
    void CleanUp()
    {
        if (Interlocked.Exchange(ref _cleaned, 1) != 0 || !Directory.Exists(scratchFolder)) return;
        foreach (var d in Directory.EnumerateDirectories(scratchFolder, "merge-*").Concat(Directory.EnumerateDirectories(scratchFolder, "lfs-*")).ToList())
            if (Directory.GetCreationTimeUtc(d) < DateTime.UtcNow.AddDays(-1)) Delete(d);
    }

    internal static void Delete(string folder)
    {
        for (int i = 0; i < 4; i++)
            try
            {
                if (!Directory.Exists(folder)) return;
                foreach (var f in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal); // git makes object files read-only
                Directory.Delete(folder, true);
                return;
            }
            catch (Exception x) when (x is IOException or UnauthorizedAccessException) { Thread.Sleep(50 << i); }
    }
}
