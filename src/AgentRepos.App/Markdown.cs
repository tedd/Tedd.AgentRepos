using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Microsoft.AspNetCore.Components;

namespace AgentRepos.App;

/// <summary>Chat text to HTML. The text comes from agents and from web pages that they read, so raw HTML and other links are not passed on.</summary>
static class Markdown
{
    static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().DisableHtml().UsePipeTables().UseTaskLists().UseEmphasisExtras().UseAutoLinks().Build();

    public static MarkupString ToHtml(string text)
    {
        try
        {
            var doc = Markdig.Markdown.Parse(text, Pipeline);
            foreach (var link in doc.Descendants<LinkInline>().ToList())
            {
                bool web = Uri.TryCreate(link.Url, UriKind.Absolute, out var u) && u.Scheme is "https" or "http";
                if (web && !link.IsImage) continue;
                // An image would be a request to a foreign server. A relative link points to a file of the agent's folder.
                var label = link.FirstChild is null ? link.Url ?? "" : string.Concat(link.Descendants<LiteralInline>().Select(l => l.Content.ToString()));
                link.ReplaceBy(new LiteralInline(link.IsImage ? "[image: " + label + "]" : label));
            }
            return new(doc.ToHtml(Pipeline));
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { return new("<p>" + System.Net.WebUtility.HtmlEncode(text) + "</p>"); }
    }

    /// <summary>A search snippet with marks around the hits.</summary>
    public static MarkupString Snippet(string s) => new(System.Net.WebUtility.HtmlEncode(s)
        .Replace(Core.Storage.SearchHit.HitStart.ToString(), "<mark>").Replace(Core.Storage.SearchHit.HitEnd.ToString(), "</mark>"));
}
