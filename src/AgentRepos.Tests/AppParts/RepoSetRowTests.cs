using AgentRepos.AppParts;
using AgentRepos.Core.Model;

namespace AgentRepos.Tests.AppParts;

public class RepoSetRowTests
{
    static readonly RepoConfig Repo = new() { Id = "r", Path = @"D:\Code\App" };
    static readonly RepoSnapshot Read = new()
    {
        RepoId = "r", Path = Repo.Path, CommonDir = @"D:\Code\App\.git", State = RepoState.Ok, LocalBranches = ["trunk"],
        Branches = [B("trunk", MergeState.Integration), B("a", MergeState.NotMerged), B("b", MergeState.Checking), B("c", MergeState.Merged)]
    };
    static BranchInfo B(string name, MergeState m) => new() { Name = name, Tip = "x", Merge = m };

    [Fact]
    public void Shows_the_branch_that_the_app_took()
    {
        var r = RepoSetRow.Of(Repo, Read);
        Assert.Equal(("App", "", "automatic: trunk"), (r.Name, r.Branches, r.Placeholder));
        Assert.False(r.HasHint || r.HasWrong || r.HasProblem);
        Assert.Contains("trunk", RepoSetRow.Of(Repo, Read with { LocalBranchGuessed = true }).Hint);
        Assert.Null(RepoSetRow.Of(Repo with { LocalBranches = ["a"] }, Read with { LocalBranchGuessed = true }).Hint);
    }

    [Fact]
    public void A_guess_says_which_branch_of_the_setting_does_not_exist()
    {
        Assert.Equal("AgentRepos took x as your local branch. Select yours.", Format.Guessed("x", []));
        Assert.Equal("The branch develop does not exist. AgentRepos took x as your local branch. Select yours.", Format.Guessed("x", ["develop"]));
        Assert.StartsWith("The branches a and b do not exist.", Format.Guessed("x", ["a", "b"]));
    }

    [Fact]
    public void Names_only_branches_that_do_not_exist()
    {
        // "a" exists, but the snapshot was read with the setting from before.
        var r = RepoSetRow.Of(Repo with { LocalBranches = ["trunk", "a", "typo"] }, Read);
        Assert.Equal(("trunk, a, typo", "No branch with the name typo"), (r.Branches, r.Wrong));
        Assert.False(RepoSetRow.Of(Repo with { LocalBranches = ["typo"] }, Read with { State = RepoState.Error }).HasWrong);
    }

    [Fact]
    public void Counts_the_branches_that_are_not_merged()
    {
        var r = RepoSetRow.Of(Repo, Read);
        Assert.Equal(("2", true), (r.NotMerged, r.HasWork));
        Assert.StartsWith("2 branches have work that is not in trunk\nThe app still checks 1 branch", r.NotMergedTip);
        Assert.Equal(("0", false), (RepoSetRow.Of(Repo, Read with { Branches = [] }) is var none ? none.NotMerged : "", none.HasWork));
    }

    [Fact]
    public void Never_shows_an_unknown_number_as_zero()
    {
        Assert.Equal("not read", RepoSetRow.Of(Repo with { Monitored = false }, Read).NotMerged);
        Assert.Equal("reading", RepoSetRow.Of(Repo, null).NotMerged);
        Assert.Equal("reading", RepoSetRow.Of(Repo, Read with { State = RepoState.NotScanned }).NotMerged);
        Assert.Equal("unknown", RepoSetRow.Of(Repo, Read with { State = RepoState.Missing }).NotMerged);
        var old = RepoSetRow.Of(Repo, Read with { State = RepoState.Error, Error = "why" });
        Assert.Equal(("2", "It cannot be read", "why"), (old.NotMerged, old.Problem, old.ProblemTip));
        Assert.Contains("The last read failed", old.NotMergedTip);
    }

    [Fact]
    public void Tells_no_problem_of_a_repository_that_is_not_monitored()
    {
        Assert.Equal("The folder does not exist now", RepoSetRow.Of(Repo, Read with { State = RepoState.Missing }).Problem);
        Assert.Null(RepoSetRow.Of(Repo with { Monitored = false }, Read with { State = RepoState.Missing }).Problem);
    }
}
