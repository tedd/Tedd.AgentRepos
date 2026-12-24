using AgentRepos.AppParts;
using AgentRepos.Core.Model;

namespace AgentRepos.Tests.AppParts;

public class BranchNamesTests
{
    static readonly string[] All = ["main", "develop", "dev-tools", "claude/develop-api"];

    [Theory]
    [InlineData(null, "")]
    [InlineData(" , ;", "")]
    [InlineData("main", "main")]
    [InlineData(" develop ,main; main  feature/x,", "develop, main, feature/x")]
    public void Makes_one_form_of_all_texts(string? text, string expected) => Assert.Equal(expected, BranchNames.ToText(BranchNames.Parse(text)));

    [Fact]
    public void Offers_the_other_names_when_the_field_opens() => Assert.Equal(["develop", "dev-tools", "claude/develop-api"], BranchNames.Offer("main", All, writing: false));

    [Theory]
    [InlineData("DEV", "develop,dev-tools,claude/develop-api")]
    [InlineData("api", "claude/develop-api")]
    [InlineData("develop, dev", "dev-tools,claude/develop-api")]
    [InlineData("main,", "develop,dev-tools,claude/develop-api")]
    [InlineData("nothing", "")]
    public void Offers_names_for_the_word_that_the_user_writes(string text, string expected) => Assert.Equal(expected, string.Join(",", BranchNames.Offer(text, All, writing: true)));

    [Fact]
    public void Does_not_offer_a_name_that_is_complete() => Assert.DoesNotContain("develop", BranchNames.Offer("develop", All, writing: true));

    [Theory]
    [InlineData("", false, "develop")]
    [InlineData("main", false, "main, develop")]
    [InlineData("main, dev", true, "main, develop")]
    [InlineData("dev", true, "develop")]
    public void Puts_the_chosen_name_into_the_text(string text, bool writing, string expected) => Assert.Equal(expected, BranchNames.Choose(text, "develop", writing));

    [Fact]
    public void Lists_names_without_a_folder_first_and_then_the_newest()
    {
        static BranchInfo B(string name, int day) => new() { Name = name, Tip = "x", TipDate = new(2026, 1, day, 0, 0, 0, TimeSpan.Zero) };
        var s = new RepoSnapshot { RepoId = "r", Path = "p", State = RepoState.Ok, Branches = [B("a/new", 9), B("old", 1), B("main", 5)] };
        Assert.Equal(["main", "old", "a/new"], BranchNames.Of(s));
        Assert.Empty(BranchNames.Of(s with { State = RepoState.Error }));
        Assert.Empty(BranchNames.Of(null));
    }
}
