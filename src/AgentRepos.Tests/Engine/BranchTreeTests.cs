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
        Assert.Empty(Of(t, TreeGroup.MergedBranches));
        var node = Assert.Single(Of(t, TreeGroup.MergedWithWork));
        Assert.False(node.AtRisk);
        Assert.True(node.NeedsAttention);
        Assert.True(Assert.Single(node.Children).AtRisk);
        Assert.Equal(T.AddDays(5), node.LastActivity);
    }

    /// <summary>The branch of the daily work has such commits at most times, so they are marked, but they are no warning.</summary>
    [Fact]
    public void A_local_branch_with_commits_that_are_not_pushed_is_open_work_but_not_at_risk()
    {
        TreeNode Node(BranchInfo b) => Assert.Single(Of(BranchTree.Build(View(new() { RepoId = "r", Path = "D:/r", Branches = [b] }), []), TreeGroup.LocalBranches));
        Assert.True(Node(Main with { Unpushed = 5 }) is { NotPushed: true, IsOpen: true, NeedsAttention: true, AtRisk: false });
        Assert.True(Node(Main) is { NotPushed: false, IsOpen: false, NeedsAttention: false });
        var t = BranchTree.Build(View(new() { RepoId = "r", Path = "D:/r", Branches = [Main, Branch("open", "o", 1, 1), Branch("done", "d", 0, 3)] }), []);
        Assert.False(Of(t, TreeGroup.OpenBranches)[0].NotPushed); // AtRisk tells it
        Assert.False(Of(t, TreeGroup.MergedBranches)[0].NotPushed); // the local branch has the commits, and its mark tells it
    }

    static WorktreeInfo Tree(string id, string? branch) => new() { Id = id, Path = "D:/" + id, Branch = branch, Work = new() };

    public static TheoryData<string> NotHarmless => ["dirty", "status error", "not read", "no .git file", "drive away", "other computer", "dropped commits", "submodule"];

    /// <summary>The group "Merged" is closed at the start, so it must have only branches without other work.</summary>
    [Theory, MemberData(nameof(NotHarmless))]
    public void A_merged_or_empty_branch_with_other_work_is_not_in_the_group_of_merged_branches(string what)
    {
        foreach (var state in new[] { MergeState.Merged, MergeState.MergedBySquash, MergeState.NoCommits })
        {
            var b = Branch("x", "x1", 0) with { Merge = state };
            var w = Tree("x", "x");
            (b, w) = what switch
            {
                "dirty" => (b, w with { Work = new() { Total = 1, Untracked = 1 } }),
                "status error" => (b, w with { StatusError = "index file corrupt" }),
                "not read" => (b, w with { Work = null }),
                "no .git file" => (b, w with { Exists = false, Work = null, Missing = WorktreeMissing.NoGitFile }),
                "drive away" => (b, w with { Exists = false, Work = null, Missing = WorktreeMissing.NotReachable }),
                "submodule" => (b, w with { ModuleWork = [new("lib", "t", 1, 0, null)] }),
                "other computer" => (b, w with { Exists = false, Work = null, Missing = WorktreeMissing.NetworkPath }),
                _ => (b with { DroppedTip = "d", DroppedCommits = 2 }, w)
            };
            var t = BranchTree.Build(View(new() { RepoId = "r", Path = "D:/r", Branches = [Main, b, Branch("done", "d1", 0)], Worktrees = [w, Tree("done", "done")] }), []);
            Assert.True(Assert.Single(Of(t, TreeGroup.MergedWithWork)).NeedsAttention);
            Assert.Equal("done", Assert.Single(Of(t, TreeGroup.MergedBranches)).Branch!.Name);
        }
    }

    [Fact]
    public void A_merged_branch_with_a_clean_or_deleted_folder_is_harmless()
    {
        var t = BranchTree.Build(View(new()
        {
            RepoId = "r", Path = "D:/r", Branches = [Main, Branch("a", "a1", 0), Branch("b", "b1", 0)],
            Worktrees = [Tree("a", "a"), Tree("b", "b") with { Exists = false, Work = null, Missing = WorktreeMissing.Deleted }]
        }), []);
        Assert.Equal(2, Of(t, TreeGroup.MergedBranches).Count);
        Assert.DoesNotContain(Of(t, TreeGroup.MergedBranches), n => n.NeedsAttention);
    }

    [Fact]
    public void A_folder_on_a_branch_without_a_commit_is_in_the_tree()
    {
        var t = BranchTree.Build(View(new() { RepoId = "r", Path = "D:/r", Worktrees = [new() { Id = "", IsMain = true, Path = "D:/r", Branch = "main", Work = new() { Total = 3, Untracked = 3 } }] }), []);
        Assert.True(Assert.Single(Of(t, TreeGroup.DetachedWorktrees)).AtRisk);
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
