using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace AgentRepos.AppParts;

/// <summary>Chat text to HTML. The text comes from agents and from web pages that they read, so raw HTML and other links are not passed on.</summary>
static class MarkdownHtml
{
    static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().DisableHtml().UsePipeTables().UseTaskLists().UseEmphasisExtras().UseAutoLinks().Build();

    public static string From(string text)
    {
        try
        {
            var doc = Markdown.Parse(text, Pipeline);
            foreach (var a in doc.Descendants<Inline>().Where(i => i is LinkInline or AutolinkInline).ToList())
            {
                var link = a as LinkInline;
                if (link is not { IsImage: true } && IsWeb(link is null ? ((AutolinkInline)a).Url : link.Url)) continue;
                if (link is { IsImage: false, IsAutoLink: false, FirstChild: not null }) { a.ReplaceBy(new ContainerInline()); continue; } // moves the label with its format
                // An image would be a request to a foreign server. A relative link points to a file of the agent's folder.
                var text1 = PlainText(a);
                a.ReplaceBy(new LiteralInline(link is { IsImage: true } ? "[image: " + text1 + "]" : text1), copyChildren: false);
            }
            return doc.ToHtml(Pipeline);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { return "<p>" + System.Net.WebUtility.HtmlEncode(text) + "</p>"; }
    }

    static bool IsWeb(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "https" or "http";

    static string PlainText(Inline i) => i switch
    {
        LiteralInline l => l.Content.ToString(),
        CodeInline c => c.Content,
        HtmlEntityInline e => e.Transcoded.ToString(),
        AutolinkInline a => a.Url,
        LineBreakInline => " ",
        LinkInline l when l.IsAutoLink || l.FirstChild is null => l.Url ?? "",
        ContainerInline c => string.Concat(c.Select(PlainText)),
        _ => ""
    };
}
