using AgentRepos.AppParts;
using AgentRepos.Core.Engine;
using AgentRepos.Core.Model;
using AgentRepos.Core.Tracking;

namespace AgentRepos.Tests.AppParts;

public class TreeRowsTests
{
    static TreeNode Branch(string name, params TreeNode[] below) => Node(new BranchInfo { Name = name, Tip = name, Ahead = 1, Merge = MergeState.NotMerged }, below);
    static TreeNode Merged(string name, params TreeNode[] below) => Node(new BranchInfo { Name = name, Tip = name, Merge = MergeState.Merged }, below);
    static TreeNode Node(BranchInfo b, params TreeNode[] below) => new(b.Key, b, null, null, null, ItemAttribution.None, null, below);
    static TreeNode Folder(string id, int files = 0, int total = 0) => Folder(new WorktreeInfo { Id = id, Path = "D:/" + id, Work = new() { Total = Math.Max(files, total), Files = [.. Enumerable.Range(1, files).Select(i => new ChangedFile("f" + i, 'M', null))] } });
    static TreeNode Folder(WorktreeInfo w) => new(w.Key, null, w, null, null, ItemAttribution.None, null, []);
    static TreeNode Stash(string oid) => new("stash:" + oid, null, null, new(0, oid, default, "wip " + oid, null), null, ItemAttribution.None, null, []);
    static TreeNode By(TreeNode n, string agent) => n with { Attribution = new() { Creator = new(agent, ClaimLevel.Certain, null, null, null) } };

    static (List<TreeRow> Rows, int Attention, int Total) Make(TreeGroup group, TreeNode[] nodes, bool all = false, string text = "", string agent = "", params string[] toggled) =>
        TreeRows.Make([new(group, nodes)], [], all, agent.Length > 0 ? new HashSet<string> { agent } : [], text, toggled.Contains);

    /// <summary>For example "└>branch:a": the lines, then + closed, - open, > nothing to open.</summary>
    static string[] Text(List<TreeRow> rows) => [.. rows.Select(r => r.Guides.Replace(' ', '.') + (r.Open switch { true => "-", false => "+", _ => ">" }) + r.Id)];

    [Fact]
    public void The_lines_show_what_is_below_what()
    {
        var (rows, _, _) = Make(TreeGroup.OpenBranches, [Branch("a", Folder("w", 1), Branch("b", Branch("c"))), Branch("d", Branch("e", Branch("f")), Branch("g"))], toggled: "worktree:w");
        Assert.Equal(["-group:OpenBranches", "-branch:a", "├-worktree:w", "│>worktree:w|f1", "└-branch:b", ".└>branch:c", "-branch:d", "├-branch:e", "│└>branch:f", "└>branch:g"], Text(rows));
        Assert.Equal(7, rows[0].Count); // all branches, also those that grew from another one
    }

    [Fact]
    public void Files_start_closed_and_children_start_open()
    {
        TreeNode[] nodes = [Branch("a", Folder("w", 2))];
        Assert.Equal(["-group:OpenBranches", "-branch:a", "└+worktree:w"], Text(Make(TreeGroup.OpenBranches, nodes).Rows));
        Assert.Equal(["-group:OpenBranches", "+branch:a"], Text(Make(TreeGroup.OpenBranches, nodes, toggled: "branch:a").Rows));
        Assert.Equal(["+group:OpenBranches"], Text(Make(TreeGroup.OpenBranches, nodes, toggled: "group:OpenBranches").Rows));
    }

    [Theory]
    [InlineData(40, 40, 40, 0)]
    [InlineData(41, 41, 40, 1)]
    [InlineData(200, 1234, 40, 1194)]
    [InlineData(3, 5, 3, 2)] // the scanner itself did not list all
    public void Many_files_end_with_the_number_of_the_others(int files, int total, int shown, int more)
    {
        var rows = Make(TreeGroup.DetachedWorktrees, [Folder("w", files, total)], toggled: "worktree:w").Rows;
        Assert.Equal(shown, rows.Count(r => r.File is not null));
        Assert.Equal(more, rows.Sum(r => r.MoreFiles));
        Assert.All(rows.Skip(2), r => Assert.Equal("worktree:w", r.Node!.Key));
        Assert.Equal(rows.Count, rows.DistinctBy(r => r.Id).Count());
    }

    [Fact]
    public void Merged_branches_are_only_in_the_full_list_and_start_closed()
    {
        Assert.Empty(Make(TreeGroup.MergedBranches, [Merged("a")]).Rows);
        Assert.Equal(["+group:MergedBranches"], Text(Make(TreeGroup.MergedBranches, [Merged("a")], all: true).Rows));
        Assert.Equal(["-group:MergedBranches", ">branch:a"], Text(Make(TreeGroup.MergedBranches, [Merged("a")], all: true, toggled: "group:MergedBranches").Rows));
        // A search must show its hits.
        Assert.Equal(["-group:MergedBranches", ">branch:a"], Text(Make(TreeGroup.MergedBranches, [Merged("a"), Merged("b")], all: true, text: "A").Rows));
    }

    [Fact]
    public void A_folder_that_is_not_read_keeps_a_merged_branch_in_the_open_work()
    {
        var unread = Folder(new WorktreeInfo { Id = "w", Path = "D:/w" });
        var (rows, attention, total) = Make(TreeGroup.MergedWithWork, [Merged("a", unread)]);
        Assert.Equal(["-group:MergedWithWork", "-branch:a", "└>worktree:w"], Text(rows));
        Assert.Equal((1, 1), (attention, total));
    }

    [Fact]
    public void A_hit_keeps_the_items_above_it_and_the_folder_of_a_branch()
    {
        TreeNode[] nodes = [Branch("a", Branch("needle", Folder("w"))), Branch("b")];
        Assert.Equal(["-group:OpenBranches", "-branch:a", "└-branch:needle", ".└>worktree:w"], Text(Make(TreeGroup.OpenBranches, nodes, text: "NEED").Rows));
        Assert.Equal(2, Make(TreeGroup.OpenBranches, nodes, text: "NEED").Rows[0].Count);
        Assert.Empty(Make(TreeGroup.OpenBranches, nodes, text: "zzz").Rows);
    }

    [Fact]
    public void An_agent_fits_as_creator_and_as_contributor()
    {
        var helped = Branch("c") with { Attribution = new() { Contributors = [new("codex", 0, 1, null, null, null, null)] } };
        var rows = Make(TreeGroup.OpenBranches, [By(Branch("a"), "codex"), By(Branch("b"), "claude"), helped], agent: "codex").Rows;
        Assert.Equal(["-group:OpenBranches", ">branch:a", ">branch:c"], Text(rows));
    }

    [Fact]
    public void The_numbers_count_a_branch_and_its_folder_as_one_item_and_do_not_change_with_the_filter()
    {
        TreeNode[] nodes = [Branch("a", Folder("w", 1), Branch("b")), Merged("c", Folder("x"))];
        foreach (var text in new[] { "", "zzz" })
        {
            var (_, attention, total) = Make(TreeGroup.OpenBranches, nodes, text: text);
            Assert.Equal((2, 3), (attention, total));
        }
    }

    [Fact]
    public void Folders_that_git_does_not_list_stand_above_the_merged_branches()
    {
        static TodoItem Left(string name, TodoState state = TodoState.Open) => new()
        {
            RepoId = "r", RepoName = "App", ItemKey = "orphan:" + name, Kind = TodoKind.OrphanFolder, Urgency = Urgency.AtRisk, Title = name, Why = "Why", Path = "D:/left/" + name, Fingerprint = "f", State = state,
            Attribution = new() { Creator = new(AgentIds.Codex, ClaimLevel.Probable, null, null, null) }
        };
        static string[] Lines(bool all, string agent = "", string text = "", bool merged = true, params string[] toggled) => Text(TreeRows.Make(merged ? [new(TreeGroup.OpenBranches, [Branch("a")]), new(TreeGroup.MergedBranches, [Merged("m")])] : [],
            [Left("x"), Left("y", TodoState.Done)], all, agent.Length > 0 ? new HashSet<string> { agent } : [], text, toggled.Contains).Rows);

        Assert.Equal(["-group:OpenBranches", ">branch:a", "-group:LeftFolders", ">orphan:x"], Lines(false));
        Assert.Equal(["-group:OpenBranches", ">branch:a", "-group:LeftFolders", ">orphan:x", ">orphan:y", "+group:MergedBranches"], Lines(true));
        Assert.Equal(["-group:LeftFolders", ">orphan:x"], Lines(false, merged: false)); // they are never "no open work"
        Assert.Equal(["-group:LeftFolders", ">orphan:x"], Lines(false, AgentIds.Codex));
        Assert.Empty(Lines(false, AgentIds.Claude));
        Assert.Equal(["-group:LeftFolders", ">orphan:y"], Lines(true, text: "LEFT/Y"));
        Assert.Equal(["+group:LeftFolders"], Lines(false, merged: false, toggled: "group:LeftFolders"));
        var (_, attention, total) = TreeRows.Make([new(TreeGroup.MergedBranches, [Merged("m")])], [Left("x"), Left("y", TodoState.Done)], false, new HashSet<string>(), "", _ => false);
        Assert.Equal((1, 3), (attention, total));
    }

    [Fact]
    public void The_same_stash_commit_two_times_is_one_line()
    {
        var (rows, attention, total) = Make(TreeGroup.Stashes, [Stash("1"), Stash("1"), Stash("2")]);
        Assert.Equal(["-group:Stashes", ">stash:1", ">stash:2"], Text(rows));
        Assert.Equal((2, 2), (attention, total));
    }
}
