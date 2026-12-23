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

    [Theory]
    [InlineData("feature/a-1", "feature/a-1")]
    [InlineData("-d", "'-d'")]
    [InlineData("it's $(x)", "'it''s $(x)'")]
    [InlineData("", "''")]
    public void Command_arguments_are_quoted(string text, string expected) => Assert.Equal(expected, GitCommands.Quote(text));
}
