using Markdig;
using Markdig.Extensions.EmphasisExtras;
using Markdig.Extensions.Tables;
using Markdig.Extensions.TaskLists;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace AgentRepos.AppParts;

[Flags] public enum RunStyle { None = 0, Bold = 1, Italic = 2, Strike = 4, Code = 8 }

/// <param name="Url">A web address, or null. Nothing else can be a link.</param>
public sealed record TextRun(string Text, RunStyle Style = RunStyle.None, string? Url = null);

/// <summary>One part of a message, from top to bottom.</summary>
/// <param name="Level">The depth in lists. 0 is outside of a list.</param>
public abstract record MessagePart(int Level);
/// <summary>A paragraph, a title or an entry of a list.</summary>
/// <param name="Heading">1 to 6, or 0.</param>
/// <param name="Marker">Stands before the first line of a list entry: "•", "1." or a box.</param>
/// <param name="Tight">The next part follows without a space, as in a list without empty lines.</param>
public sealed record TextPart(int Level, IReadOnlyList<TextRun> Runs, int Heading = 0, string? Marker = null, bool Tight = false) : MessagePart(Level);
public sealed record CodePart(int Level, string Text) : MessagePart(Level);
public sealed record TablePart(int Level, IReadOnlyList<CellAlign> Columns, IReadOnlyList<IReadOnlyList<IReadOnlyList<TextRun>>> Rows) : MessagePart(Level);
public enum CellAlign { Start, Center, End }
public sealed record QuotePart(int Level, IReadOnlyList<MessagePart> Parts) : MessagePart(Level);
public sealed record LinePart(int Level) : MessagePart(Level);

/// <summary>
/// The Markdown of a chat as parts that a control can show. The text comes from agents and from web pages that they read.
/// So only web addresses become links, an image is only a text, and HTML is shown as it is written.
/// </summary>
static class MessageParts
{
    /// <summary>More levels are shown at this depth. A line of 100 ">" would else make 100 boxes, one in the other.</summary>
    const int MaxLevel = 8, MaxQuotes = 5;
    static readonly string[] Bullets = ["•", "◦", "▪"];
    static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().DisableHtml().UsePipeTables().UseTaskLists().UseEmphasisExtras(EmphasisExtraOptions.Strikethrough).UseAutoLinks().Build();

    public static IReadOnlyList<MessagePart> From(string text)
    {
        try
        {
            var parts = new List<MessagePart>();
            foreach (var b in Markdown.Parse(text, Pipeline)) Add(b, 0, 0, false, parts);
            return parts;
        }
        // Too many levels in each other.
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { return [new TextPart(0, [new(text)])]; }
    }

    static void Add(Block block, int level, int quotes, bool tight, List<MessagePart> to)
    {
        switch (block)
        {
            case HeadingBlock h: to.Add(new TextPart(level, Runs(h.Inline), h.Level, Tight: tight)); break;
            case ParagraphBlock p: to.Add(new TextPart(level, Runs(p.Inline), Tight: tight)); break;
            case CodeBlock c: to.Add(new CodePart(level, c.Lines.ToString())); break;
            case ThematicBreakBlock: to.Add(new LinePart(level)); break;
            case Table t:
                var rows = t.OfType<TableRow>().Select(r => (IReadOnlyList<IReadOnlyList<TextRun>>)[.. r.OfType<TableCell>().Select(CellRuns)]).ToList();
                // The parser can give one more column than there are cells.
                to.Add(new TablePart(level, [.. t.ColumnDefinitions.Take(rows.Max(r => r.Count)).Select(c => c.Alignment switch { TableColumnAlign.Center => CellAlign.Center, TableColumnAlign.Right => CellAlign.End, _ => CellAlign.Start })], rows));
                break;
            case QuoteBlock q when quotes < MaxQuotes:
                var inside = new List<MessagePart>();
                foreach (var b in q) Add(b, 0, quotes + 1, false, inside);
                to.Add(new QuotePart(level, inside));
                break;
            case ListBlock l: AddList(l, level, quotes, tight, to); break;
            case LinkReferenceDefinitionGroup: break;
            case ContainerBlock c: foreach (var b in c) Add(b, level, quotes, tight, to); break;
        }
    }

    static void AddList(ListBlock list, int outer, int quotes, bool tight, List<MessagePart> to)
    {
        int level = Math.Min(outer + 1, MaxLevel);
        _ = int.TryParse(list.OrderedStart, out int number);
        foreach (var item in list.OfType<ListItemBlock>())
        {
            var marker = list.IsOrdered ? number++ + "." : Bullets[(level - 1) % Bullets.Length];
            var first = item.FirstOrDefault() as ParagraphBlock;
            var runs = Runs(first?.Inline);
            if (first?.Inline?.FirstChild is TaskList task) (marker, runs) = (task.Checked ? "☑" : "☐", Trimmed(runs));
            to.Add(new TextPart(level, runs, Marker: marker, Tight: !list.IsLoose));
            foreach (var b in first is null ? item : item.Skip(1)) Add(b, level, quotes, !list.IsLoose, to);
        }
        // After the list there is a space again.
        if (!tight && to.Count > 0 && to[^1] is TextPart last) to[^1] = last with { Tight = false };
    }

    static IReadOnlyList<TextRun> CellRuns(TableCell cell) => [.. cell.OfType<LeafBlock>().SelectMany(b => Runs(b.Inline))];

    /// <summary>The box is the marker of the entry. The space after it stays in the text.</summary>
    static IReadOnlyList<TextRun> Trimmed(IReadOnlyList<TextRun> runs) => runs.Count == 0 ? runs : [runs[0] with { Text = runs[0].Text.TrimStart() }, .. runs.Skip(1)];

    static IReadOnlyList<TextRun> Runs(ContainerInline? inline)
    {
        var runs = new List<TextRun>();
        if (inline is not null) Add(inline, RunStyle.None, null, runs);
        return runs;
    }

    static void Add(ContainerInline inline, RunStyle style, string? url, List<TextRun> to)
    {
        void Put(string text, string? link = null, RunStyle more = RunStyle.None)
        {
            if (text.Length == 0) return;
            var run = new TextRun(text, style | more, link ?? url);
            // The parser cuts the text at each special character. Fewer runs are less work for the control.
            if (to.Count > 0 && to[^1] is var last && last.Style == run.Style && last.Url == run.Url) to[^1] = last with { Text = last.Text + text };
            else to.Add(run);
        }

        foreach (var i in inline)
            switch (i)
            {
                case LiteralInline l: Put(l.Content.ToString()); break;
                case CodeInline c: Put(c.Content, more: RunStyle.Code); break;
                case HtmlEntityInline e: Put(e.Transcoded.ToString()); break;
                case LineBreakInline b: Put(b.IsHard ? "\n" : " "); break;
                case AutolinkInline a: Put(a.Url, Web(a.Url)); break;
                // An image would be a request to a foreign server.
                case LinkInline { IsImage: true } m: Put("[image: " + (m.FirstChild is null ? m.Url : string.Concat(Runs(m).Select(r => r.Text))) + "]"); break;
                // An address that the parser found in the text can miss its first part in the label, for example "tel:".
                case LinkInline l when l.FirstChild is null || l.IsAutoLink && Web(l.Url) is null: Put(l.Url ?? "", Web(l.Url)); break;
                // A relative link points to a file of the agent's folder. Only its text stays.
                case LinkInline l: Add(l, style, Web(l.Url) ?? url, to); break;
                case EmphasisInline e: Add(e, style | (e.DelimiterChar == '~' ? RunStyle.Strike : e.DelimiterCount == 2 ? RunStyle.Bold : RunStyle.Italic), url, to); break;
                case ContainerInline c: Add(c, style, url, to); break;
            }
    }

    static string? Web(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "https" or "http" && u.Host.Length > 0 ? url : null;
}
