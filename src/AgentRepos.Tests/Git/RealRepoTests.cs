using System.Collections.Concurrent;
using System.Diagnostics;
using AgentRepos.Core;
using AgentRepos.Core.Git;
using AgentRepos.Core.Model;

namespace AgentRepos.Tests.Git;

/// <summary>
/// Runs on the repositories of this computer and prints only counts and times. Run by hand:
/// AGENTREPOS_REAL_REPOS = paths, AGENTREPOS_REAL_LOCAL = local branches (else automatic), AGENTREPOS_REAL_ROOTS = folders to search, all separated by ';'.
/// </summary>
public sealed class RealRepoTests(ITestOutputHelper output) : IDisposable
{
    readonly TestFolder _dir = new();
    public void Dispose() => _dir.Dispose();
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    static string[] List(string variable) => (Environment.GetEnvironmentVariable(variable) ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    static string Counts<T>(IEnumerable<T> items) => string.Join(", ", items.GroupBy(x => x).OrderBy(g => g.Key).Select(g => $"{g.Key} {g.Count()}"));

    async Task<T> Timed<T>(string what, ConcurrentQueue<string> calls, Func<Task<T>> run)
    {
        calls.Clear();
        var t = Stopwatch.StartNew(); var r = await run(); t.Stop();
        output.WriteLine($"  {what}: {t.Elapsed.TotalSeconds:0.00} s, {calls.Count} git processes ({Counts(calls)})");
        return r;
    }

    [Fact(Explicit = true)]
    public async Task Read_and_resolve()
    {
        var paths = List("AGENTREPOS_REAL_REPOS");
        Assert.SkipWhen(paths.Length == 0, "AGENTREPOS_REAL_REPOS is not set.");
        var git = new GitRunner(); var calls = new ConcurrentQueue<string>(); git.Started = a => calls.Enqueue(a[0]);
        var reader = new RepoReader(_dir["scratch"], git);
        for (int i = 0; i < paths.Length; i++)
        {
            output.WriteLine($"Repository {i + 1}");
            var cache = new MemoryCache(); var config = new RepoConfig { Id = "r" + i, Path = paths[i], LocalBranches = [.. List("AGENTREPOS_REAL_LOCAL")] };
            var s = await Timed("first read, no status", calls, () => reader.ReadAsync(config, null, new(RefreshParts.Refs | RefreshParts.Worktrees | RefreshParts.Stashes), cache, Ct));
            var objects = Objects(s);
            s = await Timed("first read, everything", calls, () => new RepoReader(_dir["scratch"], git).ReadAsync(config, null, RefreshScope.Everything, cache, Ct));
            output.WriteLine($"  {s.State}{(s.Error is null ? "" : ", with an error text")}; {s.LocalBranches.Count} local branches, {s.Branches.Count} branches, {s.Branches.Count(b => b.CreatedAt is not null)} with a creation time ({Counts(s.Branches.Select(b => b.CreatedSource))}), {s.Branches.Count(b => b.Unpushed > 0)} unpushed ({s.Branches.Sum(b => b.Unpushed)} commits), {s.Branches.Count(b => b.UpstreamGone)} without their upstream");
            output.WriteLine($"  {s.Worktrees.Count} worktrees, {s.Worktrees.Count(w => !w.Exists)} missing, {s.Worktrees.Count(w => w.Dirty)} dirty, {s.Worktrees.Count(w => w.Exists && w.Work is null)} unread, {s.Worktrees.Count(w => w.Detached)} detached, {s.Worktrees.Count(w => w.UniqueCommits > 0)} with unique commits, {s.Worktrees.Count(w => w.Operation != GitOperation.None)} in an operation, {s.Worktrees.Count(w => w.CodexThreadId is not null)} Codex, {s.Worktrees.Count(w => w.ClaudeDesktopMark)} Claude; {s.Stashes.Count} stashes, {s.Hidden.Count} hidden");
            output.WriteLine($"  before the slow test: {Counts(s.Branches.Select(b => b.Merge))}");
            s = await Timed("second read, refs only", calls, () => reader.ReadAsync(config, s, new(RefreshParts.Refs), cache, Ct));
            if (s.State != RepoState.Ok) continue;
            s = await Timed("merge test, first", calls, () => reader.ResolveMergesAsync(config, s, cache, Ct));
            output.WriteLine($"  after it: {Counts(s.Branches.Select(b => b.Merge))}; {s.Branches.Count(b => b.Conflicts == true)} with conflicts, {s.Branches.Count(b => b.Merge == MergeState.NotMerged && b.Conflicts is null)} unknown, {s.Branches.Count(b => b.Ahead > MergeDetector.MaxCherryCommits)} above the commit limit{(s.Error is null ? "" : ", with an error text")}");
            var again = await Timed("read and merge test, cached", calls, async () => await reader.ResolveMergesAsync(config, await reader.ReadAsync(config, null, new(RefreshParts.Refs), cache, Ct), cache, Ct));
            output.WriteLine($"  the same states: {again.Branches.Select(b => (b.Tip, b.Merge)).Intersect(s.Branches.Select(b => (b.Tip, b.Merge))).Count() == s.Branches.Select(b => (b.Tip, b.Merge)).Distinct().Count()}");
            var open = await Timed("open commits", calls, () => reader.ReadOpenCommitsAsync(s, Ct));
            output.WriteLine($"  {open.Count} open commits, {open.Count(c => c.CoAuthors is not null)} with co-authors");
            var noise = await Timed("tracked build folders", calls, () => reader.FindTrackedNoiseAsync(paths[i], Core.Monitoring.NoiseFolders.Default, Ct));
            output.WriteLine($"  {noise.Count} names. Object files since the start, by any program: {Objects(s).Count(o => !objects.ContainsKey(o.Key))} new, {Objects(s).Count(o => objects.TryGetValue(o.Key, out long t) && t != o.Value)} with a new time");
        }
        using var me = Process.GetCurrentProcess();
        output.WriteLine($"Memory: {me.PeakWorkingSet64 >> 20} MB peak, {GC.GetTotalMemory(true) >> 20} MB managed at the end");
    }

    static Dictionary<string, long> Objects(RepoSnapshot s) => s.CommonDir.Length == 0 ? [] : new DirectoryInfo(Path.Combine(s.CommonDir, "objects")).EnumerateFiles("*", SearchOption.AllDirectories).ToDictionary(f => f.FullName, f => f.LastWriteTimeUtc.Ticks);

    [Fact(Explicit = true)]
    public async Task Search_folders()
    {
        var roots = List("AGENTREPOS_REAL_ROOTS");
        Assert.SkipWhen(roots.Length == 0, "AGENTREPOS_REAL_ROOTS is not set.");
        var reader = new RepoReader(_dir["scratch"]);
        for (int i = 0; i < roots.Length; i++)
        {
            var t = Stopwatch.StartNew(); var found = await reader.FindRepositoriesAsync(roots[i], 3, Ct); var search = t.Elapsed;
            t.Restart(); var ids = await Task.WhenAll(found.Select(f => reader.IdentifyAsync(f, Ct))); var identify = t.Elapsed;
            t.Restart(); var orphans = reader.FindOrphans([(roots[i], null)], Ct);
            output.WriteLine($"Folder {i + 1}: {found.Count} repositories in {search.TotalSeconds:0.00} s; identified in {identify.TotalSeconds:0.00} s ({Counts(ids.Select(x => x.State))}); {orphans.Count} orphans in {t.Elapsed.TotalSeconds:0.00} s ({Counts(orphans.Select(o => o.Reason.Contains("not this folder") ? "other folder" : o.Reason.Contains("not list") ? "not listed" : o.Reason.Contains("not exist") ? "no repository" : "damaged"))})");
            var refused = ids.Where(x => x.State == RepoState.DubiousOwnership).ToList();
            var read = await Task.WhenAll(refused.Select(x => reader.ReadAsync(new() { Id = x.CommonDir, Path = x.MainPath }, null, RefreshScope.Everything, new MemoryCache(), Ct)));
            output.WriteLine($"  read from the files only: {read.Length} repositories, {read.Sum(r => r.Branches.Count)} branches, {read.Sum(r => r.Branches.Count(b => b.CreatedAt is not null))} with a creation time, {read.Sum(r => r.Worktrees.Count)} worktrees, {read.Count(r => r.LocalBranches.Count == 1)} with a local branch");
        }
    }
}
