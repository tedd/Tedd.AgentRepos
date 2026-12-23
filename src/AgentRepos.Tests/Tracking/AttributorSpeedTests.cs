using System.Diagnostics;
using AgentRepos.Core.Git;
using AgentRepos.Core.Model;
using AgentRepos.Core.Storage;
using AgentRepos.Core.Tracking;

namespace AgentRepos.Tests.Tracking;

public sealed class AttributorSpeedTests(ITestOutputHelper output)
{
    [Fact(Explicit = true)]
    public void Large_repository_with_a_large_index_takes_well_below_one_second()
    {
        const int Conversations = 5000, Branches = 270, Worktrees = 96, Commits = 2000;
        var t0 = new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);
        using var dir = new TestFolder();
        using var store = new IndexStore(dir["index.db"]);
        string Oid(int i) => (i + 1).ToString("x8") + new string('a', 32);
        for (int a = 0; a < 4; a++)
        {
            var agent = AgentIds.Trackable[a];
            var b = new Core.Agents.ImportBatch();
            for (int c = a; c < Conversations; c += 4)
            {
                var id = "conversation-" + c; var at = t0.AddMinutes(c * 20);
                string folder = "D:/work/task" + c % 300 + "/App";
                b.Conversations.Add(new() { SourceId = id, Title = "Title " + c, Folder = folder });
                b.Paths.Add(new(id, folder, PathUse.WorkingFolder, at, at, 1));
                for (int f = 0; f < 20; f++) b.Paths.Add(new(id, folder + "/src/file" + f + ".cs", PathUse.Edit, at, at, 2));
                b.GitActions.Add(new(id, "1", GitVerb.WorktreeAdd, "feat/" + c % 400, folder, "D:/src/App", at, at.AddSeconds(3), true, false, true, "git worktree add"));
                b.GitActions.Add(new(id, "2", GitVerb.BranchCreate, "$b", null, "D:/src/App", at, at.AddSeconds(3), true, true, false, "git checkout -b $b"));
                for (int k = 0; k < 6; k++) b.GitActions.Add(new(id, "c" + k, GitVerb.Commit, null, null, folder, at.AddMinutes(k), at.AddMinutes(k).AddSeconds(3), true, false, false, "git commit"));
                b.Commits.Add(new(id, Oid(c)[..8], "feat/x", folder, at.AddSeconds(2)));
                b.BranchLinks.Add(new(id, "feat/" + c % 400, "D:/src/App", BranchRelation.StartedOn, at));
            }
            store.ForAgent(agent).Commit(b);
        }
        // Chains of commits, some branches start from another branch.
        var commits = Enumerable.Range(0, Commits).Select(i => new CommitInfo(Oid(i), i % 20 == 0 ? [] : [Oid(i - 1)], t0.AddMinutes(i * 20), t0.AddMinutes(i * 20), "Me", "", "s")).ToList();
        var snapshot = new RepoSnapshot
        {
            RepoId = "r", Path = @"D:\src\App", State = RepoState.Ok, LocalBranches = ["main"],
            Branches = [.. Enumerable.Range(0, Branches).Select(i => new BranchInfo { Name = "feat/" + i, Tip = Oid(i * 7 % Commits), Ahead = 3, Merge = MergeState.NotMerged, CreatedAt = t0.AddMinutes(i * 20), CreatedSource = i % 2 == 0 ? DateSource.Reflog : DateSource.Unknown, WorktreeId = i < Worktrees ? "w" + i : null })],
            Worktrees = [new() { Id = "", Path = @"D:\src\App", IsMain = true }, .. Enumerable.Range(0, Worktrees).Select(i => new WorktreeInfo { Id = "w" + i, Path = @"D:\work\task" + i + @"\App", Branch = "feat/" + i, Head = Oid(i * 7 % Commits), CreatedAt = t0.AddMinutes(i * 20), CreatedSource = DateSource.WorktreeFolder })]
        };
        var attributor = new Attributor();
        for (int run = 0; run < 6; run++)
        {
            // Runs 0 to 2 read all records. Later runs are as for a second repository.
            if (run < 3) attributor = new();
            long bytes = GC.GetAllocatedBytesForCurrentThread();
            var clock = Stopwatch.StartNew();
            var r = attributor.Attribute(snapshot, commits, store);
            clock.Stop();
            output.WriteLine($"run {run}: {clock.Elapsed.TotalMilliseconds:0} ms, {(GC.GetAllocatedBytesForCurrentThread() - bytes) >> 20} MB allocated, {r.Count} items, {r.Values.Count(x => x.Creator is not null)} with a creator");
            Assert.True(clock.ElapsedMilliseconds < 1000);
            Assert.True(r.Count >= Branches);
        }
    }
}
