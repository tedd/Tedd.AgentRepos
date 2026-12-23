using AgentRepos.Core.Engine;
using AgentRepos.Core.Model;

namespace AgentRepos.Tests.Engine;

public class EventTextTests
{
    static readonly DateTimeOffset T = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    static readonly RepoConfig Repo = new() { Id = "r1", Path = "D:/src/shop" };
    static ActivityEvent E(ActivityKind k, string name, string? detail = null, string? agent = null) =>
        new() { RepoId = "r1", Kind = k, Name = name, Detail = detail, Agent = agent, At = T, ItemKey = k is ActivityKind.WorktreeCreated ? "worktree:" + name : "branch:" + name };

    [Fact]
    public void A_worktree_with_its_new_branch_is_one_message()
    {
        var n = EventText.ToNotice(Repo, [E(ActivityKind.BranchCreated, "claude/x", agent: AgentIds.Claude), E(ActivityKind.WorktreeCreated, "x", "Branch claude/x", AgentIds.Claude)], T);
        Assert.Equal(("New worktree in shop", "Claude: claude/x", AgentIds.Claude), (n.Title, n.Text, n.Agent));
        Assert.Equal("repo/r1?item=worktree%3Ax", n.Route);
    }

    [Fact]
    public void Many_changes_are_one_message_with_a_count()
    {
        var n = EventText.ToNotice(Repo, [.. Enumerable.Range(1, 5).Select(i => E(ActivityKind.BranchCreated, "b" + i, agent: i == 1 ? AgentIds.Codex : null))], T);
        Assert.Equal("5 changes in shop", n.Title);
        Assert.EndsWith("and 2 more", n.Text);
        Assert.Equal("repo/r1", n.Route);
    }

    [Fact]
    public void New_commits_in_a_worktree_without_a_branch_have_their_own_words()
    {
        var e = E(ActivityKind.WorktreeUpdated, "checkout", "2 new commits: Fix the total", AgentIds.Codex) with { ItemKey = "worktree:checkout" };
        Assert.Equal("New commits in checkout", EventText.Describe(e));
        var n = EventText.ToNotice(Repo, [e], T);
        Assert.Equal(("New commits in shop", "Codex: checkout: 2 new commits: Fix the total", "repo/r1?item=worktree%3Acheckout"), (n.Title, n.Text, n.Route));
        Assert.Equal("Codex: New commits in checkout; New branch b", EventText.ToNotice(Repo, [e, E(ActivityKind.BranchCreated, "b")], T).Text);
    }

    [Fact]
    public void Each_kind_of_change_has_words()
    {
        foreach (var k in Enum.GetValues<ActivityKind>()) Assert.NotEqual("name", EventText.Describe(E(k, "name")));
    }

    [Theory]
    [InlineData("feature/a-1", "feature/a-1")]
    [InlineData("-d", "'-d'")]
    [InlineData("it's $(x)", "'it''s $(x)'")]
    [InlineData("", "''")]
    public void Command_arguments_are_quoted(string text, string expected) => Assert.Equal(expected, GitCommands.Quote(text));
}
