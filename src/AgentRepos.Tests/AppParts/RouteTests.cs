using AgentRepos.AppParts;
using AgentRepos.Core.Engine;

namespace AgentRepos.Tests.AppParts;

public class RouteTests
{
    [Theory]
    [InlineData("", "", "")]
    [InlineData("/", "", "")]
    [InlineData("todo", "todo", "")]
    [InlineData("repo/ab12?item=x", "repo", "ab12")]
    [InlineData("repo/a%2Fb", "repo", "a/b")]
    public void Reads_page_and_id(string text, string page, string id)
    {
        var r = new Route(text);
        Assert.Equal((page, id), (r.Page, r.Id));
    }

    [Fact]
    public void Reads_the_address_of_an_item_with_special_characters()
    {
        const string key = "worktree:C:/a b/c&d=e?f#g";
        var r = new Route(EventText.RouteOf("id1", key));
        Assert.Equal(("repo", "id1", key), (r.Page, r.Id, r["item"]));
        Assert.Null(r["tab"]);
    }

    [Fact]
    public void Changes_values()
    {
        var r = new Route("repo/a?item=x&tab=chats").With(("item", null), ("q", "a b&c"), ("tab", ""));
        Assert.Equal(("repo", "a", null, null, "a b&c"), (r.Page, r.Id, r["item"], r["tab"], r["q"]));
        Assert.Equal("repo/a?q=a%20b%26c", r.Text);
        Assert.Equal("todo", new Route("todo?show=done").With(("show", null)).Text);
    }

    [Theory]
    [InlineData("todo?")]
    [InlineData("todo?a")]
    [InlineData("todo?=b")]
    [InlineData("todo?&&")]
    public void Ignores_values_that_are_not_complete(string text) => Assert.Equal("todo", new Route(text).With().Text);
}
