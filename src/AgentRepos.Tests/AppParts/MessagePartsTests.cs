using AgentRepos.AppParts;

namespace AgentRepos.Tests.AppParts;

public sealed class MessagePartsTests
{
    static IEnumerable<TextRun> Runs(IEnumerable<MessagePart> parts) => parts.SelectMany(p => p switch
    {
        TextPart t => t.Runs, QuotePart q => Runs(q.Parts), TablePart t => t.Rows.SelectMany(r => r).SelectMany(c => c), CodePart c => [new TextRun(c.Text)], _ => []
    });
    static List<TextRun> Runs(string text) => [.. Runs(MessageParts.From(text))];
    static List<string> Links(string text) => [.. Runs(text).Select(r => r.Url).OfType<string>()];
    static string Text(string text) => string.Concat(Runs(text).Select(r => r.Text));

    /// <summary>One line for each part: the depth, the marker and the text.</summary>
    static string Shape(IEnumerable<MessagePart> parts) => string.Join("\n", parts.Select(p => new string('>', p.Level) + p switch
    {
        TextPart t => (t.Heading > 0 ? "h" + t.Heading + " " : "") + (t.Marker is null ? "" : t.Marker + " ") + string.Concat(t.Runs.Select(r => r.Text)) + (t.Tight ? "" : " /"),
        CodePart c => "code " + c.Text, QuotePart q => "quote [" + Shape(q.Parts) + "]", LinePart => "line",
        TablePart t => "table " + string.Join(",", t.Columns) + " " + string.Join(" / ", t.Rows.Select(r => string.Join(" | ", r.Select(c => string.Concat(c.Select(x => x.Text)))))),
        _ => "?"
    }));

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
    public void OtherSchemesAndImagesAreNoLinks(string text) => Assert.Empty(Links(text));

    [Theory]
    [InlineData("<https://example.com/a?b=c&d=e>", "https://example.com/a?b=c&d=e")]
    [InlineData("[a](https://example.com/a)", "https://example.com/a")]
    [InlineData("[a](HTTP://example.com/a)", "HTTP://example.com/a")]
    [InlineData("See https://example.com/a.", "https://example.com/a")]
    [InlineData("www.example.com", "http://www.example.com")]
    [InlineData("[a][r]\n\n[r]: https://example.com/a", "https://example.com/a")]
    [InlineData("[![b](https://example.com/b.png)](https://example.com/a)", "https://example.com/a")]
    public void WebAddressesAreLinks(string text, string url) => Assert.Equal([url], Links(text));

    [Theory]
    [InlineData("[a](https:settings)")]
    [InlineData("[a](https:/settings)")]
    [InlineData("[a](https:)")]
    [InlineData("[a](https://)")]
    public void AnAddressHasAHost(string text) => Assert.All(Links(text), a => Assert.Equal("settings", new Uri(a).Host));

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
    public void TheTextOfALinkIsShownOnce(string text, string shown) => Assert.Equal(shown, Text(text));

    [Fact]
    public void TheFormatOfALabelStays() => Assert.Equal([new("See "), new("Program.cs", RunStyle.Code)], Runs("See [`Program.cs`](src/Program.cs)"));

    [Fact]
    public void FormatsAreTogetherInOneRun() => Assert.Equal(
        [new("a "), new("b ", RunStyle.Bold), new("c", RunStyle.Bold | RunStyle.Italic), new(" "), new("d", RunStyle.Strike), new(" ~e~ "), new("f", RunStyle.Bold, "https://example.com/")],
        Runs("a **b *c*** ~~d~~ ~e~ [**f**](https://example.com/)"));

    [Theory]
    [InlineData("a\nb", "a b")]
    [InlineData("a  \nb", "a\nb")]
    [InlineData("a_b_c * 3 \\* &lt;b&gt;", "a_b_c * 3 * <b>")]
    [InlineData("<b>a</b><script>x</script>", "<b>a</b><script>x</script>")]
    [InlineData("<div>\na\n</div>", "<div> a </div>")]
    public void TextStaysAsItIsWritten(string text, string shown) => Assert.Equal(shown, Text(text));

    [Theory]
    [InlineData("# A\ntext\n\nmore", "h1 A /\ntext /\nmore /")]
    [InlineData("- a\n- b\n  - c\n\nend", ">• a\n>• b\n>>◦ c /\nend /")]
    [InlineData("- a\n\n- b", ">• a /\n>• b /")]
    [InlineData("3. a\n7. b", ">3. a\n>4. b /")]
    [InlineData("- [x] done\n- [ ] open", ">☑ done\n>☐ open /")]
    [InlineData("- a\n\n  b", ">• a /\n>b /")]
    [InlineData("-\n- ```\n  x\n  ```", ">• \n>• \n>code x")]
    [InlineData("```csharp\nint a;\n\n  b <c>\n```", "code int a;\n\n  b <c>")]
    [InlineData("a\n\n---\n\nb", "a /\nline\nb /")]
    [InlineData("> a\n>\n> - b", "quote [a /\n>• b /]")]
    [InlineData("- > a", ">• \n>quote [a /]")]
    [InlineData("| a | b | c |\n|---|:-:|--:|\n| `1` | 2 | 3 |", "table Start,Center,End a | b | c / 1 | 2 | 3")]
    [InlineData("| a | b |\n|---|---|\n| 1 |", "table Start,Start a | b / 1 | ")]
    public void Parts(string text, string shape) => Assert.Equal(shape, Shape(MessageParts.From(text)));

    [Fact]
    public void ManyLevelsDoNotMakeManyBoxes()
    {
        static int Depth(IEnumerable<MessagePart> parts) => parts.OfType<QuotePart>().Select(q => 1 + Depth(q.Parts)).DefaultIfEmpty().Max();
        Assert.Equal(5, Depth(MessageParts.From(new string('>', 60) + " a")));
        Assert.Equal("a", Text(new string('>', 60) + " a"));
        Assert.Equal(8, MessageParts.From(string.Concat(Enumerable.Range(0, 30).Select(i => new string(' ', 2 * i) + "- a\n"))).Max(p => p.Level));
        // The parser refuses this. The text is there without a format.
        Assert.Contains("a", Text(new string('>', 5000) + " a"));
    }
}
