using System.Collections.Concurrent;
using System.Diagnostics;
using AgentRepos.Core.Model;
using AgentRepos.Core.Tracking;

namespace AgentRepos.Tests.Tracking;

/// <summary>
/// The to-do list for the real repositories: branches and worktrees from the research extract, uncommitted files and pushed commits from git.
/// Squash and rebase merges are not tested here, so the list has more "not merged" items than the app. Prints only numbers.
/// </summary>
public sealed class TodoRealDataTests(ITestOutputHelper output)
{
    [Fact(Explicit = true)]
    public void Each_piece_of_work_is_listed_once()
    {
        Assert.SkipWhen(string.IsNullOrEmpty(AttributionRealDataTests.Data), "AGENTREPOS_ATTRIBUTION_DATA is not set.");
        var now = DateTimeOffset.UtcNow;
        var clock = Stopwatch.StartNew();
        var views = new ConcurrentBag<RepoView>();
        using (var state = AttributionRealDataTests.Open("gitstate.json"))
            Parallel.ForEach(state.RootElement.EnumerateArray().ToList(), new ParallelOptions { MaxDegreeOfParallelism = 8 }, g =>
            {
                var s = Complete(AttributionRealDataTests.Snapshot(g).Snapshot);
                views.Add(new(new() { Id = s.RepoId, Path = s.Path }, s, new Dictionary<string, ItemAttribution>()));
            });
        output.WriteLine($"git {clock.Elapsed.TotalSeconds:0.0} s, {views.Count} repositories, {views.Sum(v => v.Snapshot.Worktrees.Count)} worktrees, {views.Sum(v => v.Snapshot.Branches.Count)} branches");

        IReadOnlyList<TodoItem> items = [];
        for (int run = 0; run < 3; run++)
        {
            clock.Restart();
            items = TodoBuilder.Build([.. views], [], [], [], new Dictionary<string, TodoMark>(), TimeSpan.FromDays(2), now);
            output.WriteLine($"to-do list {clock.Elapsed.TotalMilliseconds:0.0} ms, {items.Count} items");
        }
        foreach (var g in items.GroupBy(i => (i.Urgency, i.Kind))) output.WriteLine($"{g.Key.Urgency} {g.Key.Kind}: {g.Count()}, in progress {g.Count(i => i.InProgress)}, longest text {g.Max(i => i.Why.Length)}");

        Assert.Equal(items.Count, items.Select(i => i.Key).Distinct().Count());
        // Plain true or false: a message of the test must not show names from this computer.
        Assert.True(items.All(i => i.Title.Length > 0));
        var keys = items.Select(i => i.Key).ToHashSet();
        foreach (var v in views)
        {
            var dirty = v.Snapshot.Worktrees.Where(w => w.Dirty).ToList();
            Assert.True(dirty.All(w => keys.Contains(v.Config.Id + "|" + w.Key)));
            // Each open branch is told exactly once: by its own item or by the item of its folder.
            var told = dirty.Select(w => w.Branch).ToHashSet();
            foreach (var b in v.Snapshot.Branches.Where(b => b.Merge == MergeState.NotMerged)) Assert.True(told.Contains(b.Name) != keys.Contains(v.Config.Id + "|" + b.Key));
        }

        clock.Restart();
        int same = views.Sum(v => SnapshotDiffer.Diff(v.Snapshot, v.Snapshot with { ScannedAt = now }, v.Attribution, now).Count);
        int all = views.Sum(v => SnapshotDiffer.Diff(v.Snapshot with { Branches = [], Worktrees = [.. v.Snapshot.Worktrees.Take(1)] }, v.Snapshot, v.Attribution, now).Count);
        output.WriteLine($"two comparisons of all repositories {clock.Elapsed.TotalMilliseconds:0.0} ms, no change {same} events, all new {all} events");
        Assert.Equal(0, same);
        Assert.Equal(views.Sum(v => v.Snapshot.Branches.Count + v.Snapshot.Worktrees.Count(w => !w.IsMain && w.Exists)), all);
    }

    static RepoSnapshot Complete(RepoSnapshot s)
    {
        // Commits that no remote has, and their parents
        var parents = new Dictionary<string, string[]>();
        foreach (var line in AttributionRealDataTests.Git(s.Path, "log", "--branches", "--format=%H %P", "--not", "--remotes").Split('\n', StringSplitOptions.RemoveEmptyEntries))
            if (line.Split(' ', StringSplitOptions.RemoveEmptyEntries) is [var id, .. var p]) parents[id] = p;
        int Unpushed(string tip)
        {
            var seen = new HashSet<string>(); var open = new Stack<string>([tip]);
            while (open.TryPop(out var c)) if (parents.TryGetValue(c, out var p) && seen.Add(c)) foreach (var x in p) open.Push(x);
            return seen.Count;
        }
        return s with
        {
            Branches = [.. s.Branches.Select(b => b with { Unpushed = Unpushed(b.Tip), Merge = b.IsLocalBranch ? b.Merge : b.Ahead == 0 ? MergeState.Merged : MergeState.NotMerged })],
            Worktrees = [.. s.Worktrees.Select(w => !Directory.Exists(w.Path) ? w with { Exists = false } : w with { Work = Work(w.Path) })]
        };
    }

    static WorkingState Work(string folder)
    {
        int total = 0, untracked = 0; DateTimeOffset? newest = null;
        var rows = AttributionRealDataTests.Git(folder, "status", "--porcelain=v1", "-z", "--no-renames", "--ignore-submodules=dirty").Split((char)0, StringSplitOptions.RemoveEmptyEntries);
        foreach (var r in rows)
        {
            if (r.Length < 4) continue;
            total++;
            if (r[0] == '?') untracked++;
            var f = new FileInfo(Path.Combine(folder, r[3..]));
            if (f.Exists && (newest is null || f.LastWriteTimeUtc > newest)) newest = f.LastWriteTimeUtc;
        }
        return new() { Total = total, Untracked = untracked, Modified = total - untracked, NewestChange = newest };
    }
}
