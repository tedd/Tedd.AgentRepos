using AgentRepos.Core.Engine;
using AgentRepos.Core.Git;
using AgentRepos.Core.Model;
using AgentRepos.Core.Tracking;

namespace AgentRepos.Tests.Engine;

public class BranchTreeTests
{
    static readonly DateTimeOffset T = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    static BranchInfo Branch(string name, string tip, int ahead = 1, int unpushed = 0, double day = 0) =>
        new() { Name = name, Tip = tip, TipDate = T.AddDays(day), CreatedAt = T.AddDays(day - 1), CreatedSource = DateSource.Reflog, Ahead = ahead, Unpushed = unpushed, Merge = ahead > 0 ? MergeState.NotMerged : MergeState.Merged };
    static CommitInfo Commit(string oid, params string[] parents) => new(oid, parents, T, T, "a", "a@example.com", oid);
    static BranchInfo Main => new() { Name = "main", Tip = "m", TipDate = T, Merge = MergeState.Integration };
    static RepoView View(RepoSnapshot s) => new(new RepoConfig { Id = "r", Path = "D:/r" }, s with { State = RepoState.Ok, LocalBranches = ["main"] }, new Dictionary<string, ItemAttribution>());
    static IReadOnlyList<TreeNode> Of(IReadOnlyList<TreeSection> t, TreeGroup g) => t.FirstOrDefault(s => s.Group == g)?.Nodes ?? [];

    [Fact]
    public void A_branch_that_continues_another_open_branch_is_below_it()
    {
        var t = BranchTree.Build(View(new() { RepoId = "r", Path = "D:/r", Branches = [Main, Branch("a", "a2", 2), Branch("a-next", "b1", 3), Branch("other", "o1")] }),
            [Commit("a1", "m"), Commit("a2", "a1"), Commit("b1", "a2"), Commit("o1", "m")]);
        var open = Of(t, TreeGroup.OpenBranches);
        Assert.Equal(["a", "other"], open.Select(n => n.Branch!.Name).Order());
        Assert.Equal("a-next", Assert.Single(open.Single(n => n.Branch!.Name == "a").Children).Branch!.Name);
    }

    [Fact]
    public void Two_branches_on_the_same_commit_are_not_parents_of_each_other()
    {
        var p = BranchTree.FindParents([Branch("a", "x"), Branch("b", "x")], [Commit("x", "m")]);
        Assert.Empty(p);
    }

    [Fact]
    public void A_worktree_is_below_its_branch_and_makes_it_need_attention()
    {
        var merged = Branch("done", "d", 0);
        var t = BranchTree.Build(View(new()
        {
            RepoId = "r", Path = "D:/r",
            Branches = [Main, merged],
            Worktrees = [new() { Id = "w", Path = "D:/w", Branch = "done", Work = new() { Total = 2, Modified = 2, NewestChange = T.AddDays(5) } }]
        }), []);
        var node = Assert.Single(Of(t, TreeGroup.MergedBranches));
        Assert.False(node.AtRisk);
        Assert.True(node.NeedsAttention);
        Assert.True(Assert.Single(node.Children).AtRisk);
        Assert.Equal(T.AddDays(5), node.LastActivity);
    }

    [Fact]
    public void Folders_without_a_branch_and_missing_folders_have_their_own_groups()
    {
        var t = BranchTree.Build(View(new()
        {
            RepoId = "r", Path = "D:/r",
            Branches = [Main],
            Worktrees = [new() { Id = "", IsMain = true, Path = "D:/r", Branch = "main" }, new() { Id = "free", Path = "D:/f", UniqueCommits = 1 }, new() { Id = "gone", Path = "D:/g", Exists = false }, new() { Id = "gone2", Path = "D:/g2", Exists = false, Branch = "deleted" }]
        }), null);
        Assert.Equal("free", Assert.Single(Of(t, TreeGroup.DetachedWorktrees)).Worktree!.Id);
        Assert.Equal(["gone", "gone2"], Of(t, TreeGroup.MissingFolders).Select(n => n.Worktree!.Id).Order());
        Assert.True(Assert.Single(Assert.Single(Of(t, TreeGroup.LocalBranches)).Children).Worktree!.IsMain);
    }
}
