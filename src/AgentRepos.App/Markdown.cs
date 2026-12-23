using AgentRepos.AppParts;
using Microsoft.AspNetCore.Components;

namespace AgentRepos.App;

static class Markdown
{
    public static MarkupString ToHtml(string text) => new(MarkdownHtml.From(text));

    /// <summary>A search snippet with marks around the hits.</summary>
    public static MarkupString Snippet(string s) => new(System.Net.WebUtility.HtmlEncode(s)
        .Replace(Core.Storage.SearchHit.HitStart.ToString(), "<mark>").Replace(Core.Storage.SearchHit.HitEnd.ToString(), "</mark>"));
}
