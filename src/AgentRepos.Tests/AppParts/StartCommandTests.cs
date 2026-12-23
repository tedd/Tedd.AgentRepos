using AgentRepos.AppParts;

namespace AgentRepos.Tests.AppParts;

public sealed class StartCommandTests
{
    static string Show(StartCommand c) => c.Action + "|" + c.Route;

    [Theory]
    [InlineData("", "Show|")]
    [InlineData("--tray", "Tray|")]
    [InlineData("--hide", "Hide|")]
    [InlineData("--exit", "Exit|")]
    [InlineData("--route=todo", "Show|todo")]
    [InlineData("--route=/todo", "Show|todo")]
    [InlineData("--tray --route=todo", "Tray|todo")]
    [InlineData("--unknown", "Show|")]
    [InlineData("--exitcode", "Show|")]
    [InlineData("--route=repo/r1?item=branch%3Afix--exit-code", "Show|repo/r1?item=branch%3Afix--exit-code")]
    [InlineData("--route=repo/r1?item=branch%3Afix--hide", "Show|repo/r1?item=branch%3Afix--hide")]
    [InlineData("--route=", "Show|")]
    [InlineData("--route=https://example.com/", "Show|")]
    [InlineData("--route=javascript:alert(1)", "Show|")]
    [InlineData("--route=\\\\server\\share", "Show|")]
    [InlineData("--route=//example.com/", "Show|example.com/")]
    public void ReadsWholeArguments(string args, string expected)
    {
        var c = StartCommand.Parse(args.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        Assert.Equal(expected, Show(c));
        Assert.Equal(c, StartCommand.FromText(c.ToText())); // the way to the running app
    }

    [Theory]
    [InlineData("repo/r1?item=branch%3Afix--exit-code", "Show|repo/r1?item=branch%3Afix--exit-code")]
    [InlineData("todo\n--exit", "Show|")]
    [InlineData(null, "Show|")]
    public void APopUpOnlyOpensAPage(string? route, string expected) => Assert.Equal(expected, Show(StartCommand.FromText(StartCommand.Open(route).ToText())));
}
