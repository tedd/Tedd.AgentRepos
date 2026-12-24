using AgentRepos.Core.Engine;
using AgentRepos.Core.Model;
using AgentRepos.Core.Tracking;
using static AgentRepos.Tests.Engine.EngineHarness;

namespace AgentRepos.Tests.Engine;

public class CoverageTests
{
    static RepoView Repo(string id, RepoState state = RepoState.Ok, bool on = true, BranchInfo[]? branches = null, WorktreeInfo[]? trees = null) =>
        new(new() { Id = id, Path = "D:/src/" + id, Monitored = on }, new() { RepoId = id, Path = "D:/src/" + id, State = state, Branches = branches ?? [], Worktrees = trees ?? [] }, new Dictionary<string, ItemAttribution>());
    static WorktreeInfo Tree(string id) => new() { Id = id, Path = "D:/wt/" + id, Work = Clean };
    static BranchInfo Checking(string name) => Branch(name) with { Merge = MergeState.Checking };

    [Fact]
    public void Everything_is_known_only_when_all_was_read()
    {
        var c = Coverage.Of([Repo("a", branches: [Branch("x")], trees: [Tree("1"), Tree("2") with { Work = Dirty() }, Tree("3") with { Exists = false, Missing = WorktreeMissing.Deleted, Work = null }]), Repo("b", on: false)]);
        Assert.Equal(new Coverage(1, 1, 0, 0, 0, 0), c);
        Assert.True(c.Complete);
        Assert.Null(c.Text);
    }

    [Fact]
    public void An_unknown_status_is_not_clean()
    {
        var c = Coverage.Of([Repo("a", trees: [Tree("1") with { StatusError = "locked" }, Tree("2") with { Work = null }, Tree("3") with { Exists = false, Missing = WorktreeMissing.NotReachable, Work = null },
            Tree("4") with { Exists = false, Missing = WorktreeMissing.NoGitFile, Work = null }, Tree("5") with { Exists = false, Missing = WorktreeMissing.NetworkPath, Work = null }, Tree("6")])]);
        Assert.Equal(5, c.StatusUnknown);
        Assert.False(c.Complete);
        Assert.Equal("It is not known if 5 worktrees have uncommitted files.", c.Text);
    }

    [Fact]
    public void Old_data_counts_as_not_read_and_a_failed_repository_counts_once()
    {
        var c = Coverage.Of([Repo("a"), Repo("b", RepoState.NotScanned), Repo("c", RepoState.Error, branches: [Checking("x")], trees: [Tree("1") with { Work = null }]), Repo("d", RepoState.Missing)], r => r.Config.Id is "a" or "c");
        Assert.Equal(new Coverage(4, 0, 2, 2, 0, 0), c);
        Assert.Equal("2 repositories are not read yet and 2 repositories cannot be read.", c.Text);
    }

    [Fact]
    public void With_a_guessed_local_branch_nothing_is_surely_merged()
    {
        var a = Repo("a");
        var c = Coverage.Of([a with { Snapshot = a.Snapshot with { LocalBranches = ["agent/x"], LocalBranchGuessed = true } }, Repo("b")]);
        Assert.Equal(new Coverage(2, 0, 0, 0, 0, 0, 1), c);
        Assert.False(c.Complete);
        Assert.Equal("The local branch of 1 repository is a guess.", c.Text);
    }

    [Theory]
    [InlineData(0, 0, 0, 0, 0, 0, "No repository is in the list.")]
    [InlineData(0, 3, 0, 0, 0, 0, "No repository is monitored.")]
    [InlineData(5, 0, 1, 0, 0, 0, "1 repository is not read yet.")]
    [InlineData(5, 0, 0, 1, 0, 0, "1 repository cannot be read.")]
    [InlineData(5, 0, 0, 0, 1, 0, "The app still checks if 1 branch is merged.")]
    [InlineData(5, 0, 0, 0, 1200, 0, "The app still checks if 1,200 branches are merged.")]
    [InlineData(5, 0, 0, 0, 0, 1, "It is not known if 1 worktree has uncommitted files.")]
    [InlineData(5, 1, 2, 1, 3, 2, "2 repositories are not read yet, 1 repository cannot be read, the app still checks if 3 branches are merged and it is not known if 2 worktrees have uncommitted files.")]
    public void The_sentence_says_what_is_not_known(int on, int off, int reading, int bad, int checking, int unknown, string text)
    {
        var c = new Coverage(on, off, reading, bad, checking, unknown);
        Assert.False(c.Complete);
        Assert.Equal(text, c.Text);
    }

    [Fact]
    public async Task The_engine_counts_repositories_that_are_off_and_data_of_the_last_run()
    {
        using var h = new EngineHarness();
        h.Add("r1");
        h.Add("r2");
        await h.RunOnceAsync();
        await using var e = h.Create();
        Assert.Equal(new Coverage(2, 0, 2, 0, 0, 0), e.Coverage);
        e.Start();
        await Until(() => e.Coverage.Complete, "all is known");
        e.UpdateRepo("r1", r => r with { Monitored = false });
        Assert.Equal(new Coverage(1, 1, 0, 0, 0, 0), e.Coverage);
        e.UpdateRepo("r2", r => r with { Monitored = false });
        Assert.Equal("No repository is monitored.", e.Coverage.Text);
    }
}
