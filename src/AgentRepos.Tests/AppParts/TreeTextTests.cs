using AgentRepos.AppParts;
using AgentRepos.Core.Engine;
using AgentRepos.Core.Model;

namespace AgentRepos.Tests.AppParts;

public class TreeTextTests
{
    static readonly RepoSnapshot Repo = new() { RepoId = "r", Path = "D:/r", LocalBranches = ["main"] };
    static BranchInfo Open(int ahead = 3, int unpushed = 0) => new() { Name = "x", Tip = "t", Ahead = ahead, Unpushed = unpushed, Merge = MergeState.NotMerged };
    static WorktreeInfo Folder(WorkingState? work = null) => new() { Id = "w", Path = "D:/w", Branch = "x", Work = work };
    static TreeNode Node(BranchInfo b, params TreeNode[] below) => new(b.Key, b, null, null, null, ItemAttribution.None, null, below);
    static TreeNode Node(WorktreeInfo w) => new(w.Key, null, w, null, null, ItemAttribution.None, null, []);

    /// <summary>What is not known must not look like clean or like zero.</summary>
    [Fact]
    public void Only_a_complete_read_says_clean()
    {
        var clean = new WorkingState();
        Assert.Equal("clean", TreeText.Files(Node(Folder(clean)), null, true).Text);
        Assert.Equal("not read", TreeText.Files(Node(Folder()), null, true).Text);
        Assert.Equal("unknown", TreeText.Files(Node(Folder(clean) with { StatusError = "index file corrupt" }), null, true).Text);
        var gone = Node(Folder(clean) with { Exists = false, Missing = WorktreeMissing.NotReachable });
        Assert.Equal(Mark.None, TreeText.Files(gone, null, true));
        Assert.Equal("drive not there", Assert.Single(TreeText.Marks(gone, Repo)).Text);
    }

    [Fact]
    public void Old_files_after_a_failed_read_have_a_warning()
    {
        var m = TreeText.Files(Node(Folder(new() { Total = 3, Modified = 3 }) with { StatusError = "index file corrupt" }), null, true);
        Assert.Equal(("3 files", "warning"), (m.Text, m.Icon));
        Assert.Contains("index file corrupt", m.Tip);
    }

    [Fact]
    public void A_closed_branch_shows_the_files_of_its_folder()
    {
        var n = Node(Open(), Node(Folder(new() { Total = 2, Modified = 2 })));
        Assert.Equal("2 files", TreeText.Files(n, false, true).Text);
        Assert.Equal(Mark.None, TreeText.Files(n, true, true));
        Assert.Equal(Mark.None, TreeText.Files(Node(Open()), null, true));
    }

    [Theory]
    [InlineData(1, true, "1 commit")]
    [InlineData(9_999, true, "9,999 commits")]
    [InlineData(12_345, true, "12 k commits")]
    [InlineData(9_999, false, "9,999")]
    [InlineData(12_345, false, "12 k")]
    public void A_number_fits_the_column_and_the_tooltip_has_all_of_it(int n, bool words, string text)
    {
        var commits = TreeText.Commits(Node(Open(n)), words);
        Assert.Equal(text, commits.Text);
        if (text != "1 commit" && text != "9,999 commits") Assert.StartsWith(n.ToString("N0", System.Globalization.CultureInfo.InvariantCulture) + " commits", commits.Tip);
        var pushed = TreeText.Pushed(Node(Open(n, n)), words);
        Assert.Equal(text, pushed.Text);
        Assert.EndsWith(" only on this computer", pushed.Tip);
    }

    [Fact]
    public void Without_words_a_mark_is_only_its_picture_and_the_tooltip_has_the_words()
    {
        Assert.Equal(new Mark("", "warning", BadgeKind.Warning, "unknown\nwhy"), new Mark("unknown", "warning", BadgeKind.Warning, "why").Short());
        Assert.Equal(new Mark("locked"), new Mark("locked").Short());
    }

    [Fact]
    public void Work_that_no_remote_has_is_visible_on_a_local_branch_and_in_a_submodule()
    {
        var m = TreeText.Pushed(Node(Open(0, 2) with { Merge = MergeState.Integration }), true);
        Assert.Equal(("2 commits", BadgeKind.Warning), (m.Text, m.Kind));
        m = Assert.Single(TreeText.Marks(Node(Folder(new()) with { ModuleWork = [new("lib", "m", 1, 0, null)] }), Repo with { Branches = [Open()] }));
        Assert.Equal(("submodule not pushed", BadgeKind.Critical, "lib: 1 commit that no remote has"), (m.Text, m.Kind, m.Tip));
    }

    [Fact]
    public void Below_the_title_each_number_says_what_it_is()
    {
        var l = TreeText.Below(Node(Open(4, 2), Node(Folder(new() { Total = 5, Modified = 5 }))), false);
        Assert.Equal(["5", "4", "2"], l.Select(m => m.Text));
        Assert.Equal(["file", "branch", "push"], l.Select(m => m.Icon));
        Assert.Equal(["Uncommitted: 5 files", "Not merged: 4 commits", "2 commits only on this computer"], l.Select(m => m.Tip));
        Assert.Equal(["clean"], TreeText.Below(Node(Folder(new())), null).Select(m => m.Text));
    }

    [Fact]
    public void The_name_for_a_screen_reader_has_the_titles_of_the_columns()
    {
        var n = Node(Open(4, 2), Node(Folder(new() { Total = 1, Modified = 1 })));
        Assert.Equal("x, 1 file uncommitted, 4 commits not merged, 2 commits not pushed, closed", TreeText.Name(n, "x", TreeText.Marks(n, Repo), false));
        Assert.Equal("w, worktree, clean", TreeText.Name(Node(Folder(new())), "w", [], null));
    }

    [Fact]
    public void Lists_with_the_same_marks_are_equal()
    {
        Assert.Equal(new Marks(new Mark("a"), new Mark("b")), new Marks(new Mark("a"), new Mark("b")));
        Assert.NotEqual(new Marks(new Mark("a")), new Marks(new Mark("b")));
        Assert.NotEqual(new Marks(new Mark("a")), new Marks());
    }
}
