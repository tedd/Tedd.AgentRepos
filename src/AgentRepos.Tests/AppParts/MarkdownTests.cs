using System.Net;
using System.Text.RegularExpressions;
using AgentRepos.AppParts;

namespace AgentRepos.Tests.AppParts;

public sealed partial class MarkdownTests
{
    [GeneratedRegex("""\b(href|src|action|formaction|srcset|style|on\w+)\s*=\s*["']?([^"'>]*)""", RegexOptions.IgnoreCase)] private static partial Regex Attribute { get; }
    [GeneratedRegex("<[^>]*>")] private static partial Regex Tag { get; }

    static List<(string Name, string Value)> Attributes(string html) => [.. Tag.Matches(html).SelectMany(t => Attribute.Matches(t.Value)).Select(m => (m.Groups[1].Value.ToLowerInvariant(), WebUtility.HtmlDecode(m.Groups[2].Value)))];
    static string Text(string html) => WebUtility.HtmlDecode(Tag.Replace(html, "")).Trim();

    [Theory]
    [InlineData("<search-ms:query=x&crumb=location:c>")]
    [InlineData("<ms-settings:about>")]
    [InlineData("<file:///c:/windows/system32/calc.exe>")]
    [InlineData("<javascript:alert(1)>")]
    [InlineData("<JaVaScRiPt:alert(1)>")]
    [InlineData("<vscode://file/c:/a.txt>")]
    [InlineData("<user@example.com>")]
    [InlineData("<mailto:user@example.com?body=x>")]
    [InlineData("[a](ms-settings:about)")]
    [InlineData("[a](javascript:alert(1))")]
    [InlineData("[a](JAVASCRIPT:alert(1))")]
    [InlineData("[a](<java\tscript:alert(1)>)")]
    [InlineData("[a](&#106;avascript:alert(1))")]
    [InlineData("[a](&Tab;javascript:alert(1))")]
    [InlineData("[a](\\javascript:alert(1))")]
    [InlineData("[a](data:text/html;base64,PHNjcmlwdD4=)")]
    [InlineData("[a](vbscript:msgbox)")]
    [InlineData("[a](file://server/share/x.exe)")]
    [InlineData("[a](\\\\server\\share\\x.exe)")]
    [InlineData("[a](//server/share)")]
    [InlineData("[a](c:/windows/system32/calc.exe)")]
    [InlineData("[a](blob:https://example.com/1)")]
    [InlineData("[a](view-source:https://example.com)")]
    [InlineData("[a](src/Program.cs)")]
    [InlineData("[a](#top)")]
    [InlineData("[a](<>)")]
    [InlineData("[a][r]\n\n[r]: ms-settings:about")]
    [InlineData("[r]\n\n[r]: <javascript:alert(1)> 'title'")]
    [InlineData("ftp://example.com/x")]
    [InlineData("mailto:user@example.com")]
    [InlineData("tel:123")]
    [InlineData("![a](https://example.com/track.png)")]
    [InlineData("![a](file://server/share/x.png)")]
    [InlineData("![a][r]\n\n[r]: https://example.com/track.png")]
    [InlineData("[![a](https://example.com/track.png)](ms-settings:about)")]
    [InlineData("<a href='ms-settings:about'>a</a>")]
    [InlineData("<img src=x onerror=alert(1)>")]
    [InlineData("<iframe src='https://example.com'></iframe>")]
    [InlineData("| a |\n|---|\n| <ms-settings:about> |")]
    [InlineData("- [ ] <ms-settings:about>")]
    [InlineData("**<ms-settings:about>** ~~[a](tel:1)~~")]
    [InlineData("# <ms-settings:about>")]
    [InlineData("> <ms-settings:about>")]
    public void OtherSchemesAndImagesAreNoLinks(string text) => Assert.DoesNotContain(Attributes(MarkdownHtml.From(text)), a => a.Name is not "style");

    [Theory]
    [InlineData("<https://example.com/a?b=c&d=e>", "https://example.com/a?b=c&d=e")]
    [InlineData("[a](https://example.com/a)", "https://example.com/a")]
    [InlineData("[a](HTTP://example.com/a)", "HTTP://example.com/a")]
    [InlineData("See https://example.com/a.", "https://example.com/a")]
    [InlineData("www.example.com", "http://www.example.com")]
    [InlineData("[a][r]\n\n[r]: https://example.com/a", "https://example.com/a")]
    [InlineData("[![b](https://example.com/b.png)](https://example.com/a)", "https://example.com/a")]
    public void WebAddressesAreLinks(string text, string url) => Assert.Equal([("href", url)], Attributes(MarkdownHtml.From(text)));

    // The browser completes an address without a host with the address of the page.
    [Theory]
    [InlineData("[a](https:settings)")]
    [InlineData("[a](https:/settings)")]
    [InlineData("[a](https:)")]
    [InlineData("[a](https://)")]
    public void AnAddressHasAHost(string text) => Assert.All(Attributes(MarkdownHtml.From(text)), a => Assert.StartsWith("https://settings", a.Value));

    [Theory]
    [InlineData("See [Program.cs](src/Program.cs) and [b](tel:123).", "See Program.cs and b.")]
    [InlineData("See tel:123 now", "See tel:123 now")]
    [InlineData("mailto:user@example.com", "mailto:user@example.com")]
    [InlineData("ftp://example.com/x", "ftp://example.com/x")]
    [InlineData("See [`Program.cs`](src/Program.cs)", "See Program.cs")]
    [InlineData("[a **b** `c` d](x/y)", "a b c d")]
    [InlineData("[a &amp; b](x/y)", "a & b")]
    [InlineData("[](x/y)", "x/y")]
    [InlineData("<ms-settings:about>", "ms-settings:about")]
    [InlineData("<user@example.com>", "user@example.com")]
    [InlineData("![a `b` &amp; c](x.png)", "[image: a b & c]")]
    [InlineData("![](x.png)", "[image: x.png]")]
    [InlineData("[![a](x.png)](y)", "[image: a]")]
    [InlineData("[![a](x.png)](https://example.com)", "[image: a]")]
    [InlineData("[one](a) [two](b) [three](c)", "one two three")]
    [InlineData("[<b>a</b>](x)", "<b>a</b>")]
    public void TheTextOfALinkIsShownOnce(string text, string shown) => Assert.Equal(shown, Text(MarkdownHtml.From(text)));

    [Fact]
    public void TheFormatOfALabelStays() => Assert.Equal("<p>See <code>Program.cs</code></p>\n", MarkdownHtml.From("See [`Program.cs`](src/Program.cs)"));
}
