using System.Globalization;
using AgentRepos.Core.Model;
using AgentRepos.Core.Tracking;

namespace AgentRepos.Tests.Tracking;

public sealed class ItemTextTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(0, "just now")] [InlineData(59, "just now")] [InlineData(-30, "just now")] [InlineData(60, "1 minute ago")] [InlineData(3599, "59 minutes ago")]
    [InlineData(3600, "1 hour ago")] [InlineData(86400, "1 day ago")] [InlineData(12 * 86400 + 5, "12 days ago")] [InlineData(75 * 86400, "2 months ago")]
    [InlineData(800 * 86400, "2 years ago")] [InlineData(-9 * 86400, "at a time in the future")]
    public void Age_rounds_down_and_uses_singular_and_plural(int seconds, string expected) => Assert.Equal(expected, ItemText.Age(Now.AddSeconds(-seconds), Now));

    [Fact]
    public void Unknown_time_is_not_a_number() => Assert.Equal("at an unknown time", ItemText.Age(null, Now));

    [Fact]
    public void Texts_do_not_change_with_the_language_of_Windows()
    {
        var old = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("nb-NO");
            Assert.Equal("1,200 commits", ItemText.Count(1200, "commit"));
            Assert.Equal("1 Dec 2026 13:05", ItemText.Date(new(2026, 12, 1, 13, 5, 0, TimeSpan.Zero), TimeZoneInfo.Utc));
        }
        finally { CultureInfo.CurrentCulture = old; }
    }

    static BranchInfo B(MergeState m, int ahead = 0, int unpushed = 0, string? into = null, bool? conflicts = null) =>
        new() { Name = "feat/x", Tip = "1", Merge = m, Ahead = ahead, Unpushed = unpushed, MergedInto = into, Conflicts = conflicts };

    [Fact]
    public void Branch_state_tells_where_the_commits_are()
    {
        Assert.Equal("Not merged, 3 commits only on this computer", ItemText.BranchState(B(MergeState.NotMerged, 3, 3)));
        Assert.Equal("Not merged, 1 commit only on this computer, conflicts with main", ItemText.BranchState(B(MergeState.NotMerged, 1, 1, conflicts: true), "main"));
        Assert.Equal("Not merged, 5 commits, 2 only on this computer", ItemText.BranchState(B(MergeState.NotMerged, 5, 2)));
        Assert.Equal("Not merged, 5 commits, all pushed", ItemText.BranchState(B(MergeState.NotMerged, 5)));
        Assert.Equal("Merged by squash into main", ItemText.BranchState(B(MergeState.MergedBySquash, 2, 2, "main")));
        Assert.Equal("Merged into dev", ItemText.BranchState(B(MergeState.Merged, 0, 0, "dev"), "main"));
        Assert.Equal("Checking if it is merged", ItemText.BranchState(B(MergeState.Checking, 4, 4)));
        Assert.Equal(["Local branch", "Local branch, 1 commit not pushed", "Local branch, 1,200 commits not pushed"], new[] { 0, 1, 1200 }.Select(n => ItemText.BranchState(B(MergeState.Integration, 0, n))));
        Assert.Equal("No own commits", ItemText.BranchState(B(MergeState.NoCommits)));
        Assert.StartsWith("No common history with main, 7 commits only", ItemText.BranchState(B(MergeState.Unrelated, 7, 7), "main"));
    }

    [Fact]
    public void Branch_state_tells_about_removed_commits()
    {
        var b = B(MergeState.NoCommits) with { DroppedTip = "0123456789abcdef", DroppedCommits = 2 };
        Assert.Equal("No own commits, a reset or rebase removed 2 commits", ItemText.BranchState(b));
        Assert.Equal("Merged into main, a reset or rebase removed 1 commit", ItemText.BranchState(b with { Merge = MergeState.Merged, MergedInto = "main", DroppedCommits = 1 }));
        Assert.Equal("Not merged, 1 commit only on this computer, a reset or rebase removed 2 commits", ItemText.BranchState(b with { Merge = MergeState.NotMerged, Ahead = 1, Unpushed = 1 }));
    }

    [Fact]
    public void Unpushed_commits_of_the_local_branch_below_are_not_counted_for_the_branch() =>
        Assert.Equal("Not merged, 2 commits only on this computer", ItemText.BranchState(B(MergeState.NotMerged, 2, 9)));

    [Fact]
    public void Work_state_lists_only_what_exists()
    {
        Assert.Equal("2 staged, 5 modified, 1 new file", ItemText.WorkState(new() { Staged = 2, Modified = 5, Untracked = 1, Total = 8 }));
        Assert.Equal("1 conflict, 3 deleted, 2 new files", ItemText.WorkState(new() { Conflicted = 1, Deleted = 3, Untracked = 2, Total = 6 }));
        Assert.Equal("No uncommitted changes", ItemText.WorkState(new()));
        Assert.Equal("Not read yet", ItemText.WorkState(null));
    }

    static ItemAttribution A(string agent, ClaimLevel level, string? second = null) => new()
    {
        Creator = new(agent, level, new(2026, 12, 14, 13, 53, 0, TimeSpan.Zero), null, null),
        RunnerUp = second is null ? null : new(second, ClaimLevel.Probable, null, null, null)
    };

    [Fact]
    public void Creator_text_follows_the_level()
    {
        Assert.Equal("Created by Claude", ItemText.Creator(A(AgentIds.Claude, ClaimLevel.Certain)));
        Assert.Equal("Probably Codex", ItemText.Creator(A(AgentIds.Codex, ClaimLevel.Probable)));
        Assert.Equal("Possibly Cursor", ItemText.Creator(A(AgentIds.Cursor, ClaimLevel.Possible)));
        Assert.Equal("Codex or Jules", ItemText.Creator(A(AgentIds.Codex, ClaimLevel.Probable, AgentIds.Jules)));
        Assert.Equal("No agent record found", ItemText.Creator(ItemAttribution.None));
        Assert.Equal("Probably created by Codex, 14 Dec 2026 13:53", ItemText.CreatorTooltip(A(AgentIds.Codex, ClaimLevel.Probable), TimeZoneInfo.Utc));
        Assert.Equal("No agent record found", ItemText.CreatorTooltip(ItemAttribution.None));
    }

    [Fact]
    public void Workers_are_named_when_the_creator_is_not_known()
    {
        var a = new ItemAttribution { Contributors = [new(AgentIds.Claude, 1, 2, null, null, null, null), new(AgentIds.Codex, 0, 1, null, null, null, null), new(AgentIds.Cursor, 0, 0, null, null, null, null)] };
        Assert.Equal("Worked on by Claude and Codex", ItemText.Creator(a));
        Assert.Equal("Claude made 1 commit and 2 edits", ItemText.Contribution(a.Contributors[0]));
        Assert.Equal("Cursor had a session here", ItemText.Contribution(a.Contributors[2]));
    }

    static IReadOnlyDictionary<string, string> Titles(params string[] paths) => ItemText.WorktreeTitles(new()
    {
        RepoId = "r", Path = @"D:\src\App",
        Worktrees = [new() { Id = "", Path = @"D:\src\App", IsMain = true }, .. paths.Select((p, i) => new WorktreeInfo { Id = "w" + i, Path = p })]
    });

    [Fact]
    public void Worktree_title_is_the_part_of_the_path_that_differs()
    {
        var t = Titles(@"D:\work\speed\App", @"D:\work\speed\base\App", @"D:\work\docs\App", @"D:\src\App\.claude\worktrees\calm-owl-1a2b3c");
        Assert.Equal(["Main checkout", "speed", "speed/base", "docs", "calm-owl-1a2b3c"], [t[""], t["w0"], t["w1"], t["w2"], t["w3"]]);
        // The same last folder at two places
        var u = Titles(@"D:\one\fix", @"D:\two\fix");
        Assert.Equal(["one/fix", "two/fix"], [u["w0"], u["w1"]]);
        Assert.Equal("App", Titles(@"E:\App")["w0"]);
        // Folders of agents, together with worktrees at other places of the same disk
        var a = Titles(@"D:\me\.cursor\worktrees\App\cart", @"D:\me\.codex\worktrees\1a2b\App", @"D:\other\place", @"D:\me\worktrees\App");
        Assert.Equal(["cart", "1a2b", "place"], [a["w0"], a["w1"], a["w2"]]);
    }
}
