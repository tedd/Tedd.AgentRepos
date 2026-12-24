using Microsoft.Maui.Handlers;

namespace AgentRepos.App.Controls;

/// <summary>A label whose text the user can select and copy.</summary>
public sealed class SelectableLabel : Label;

/// <summary>A search result with marks on the hits. The text has the marks of <see cref="SearchHit"/>.</summary>
public sealed class HitLabel : Label
{
    public static readonly BindableProperty SnippetProperty = BindableProperty.Create(nameof(Snippet), typeof(string), typeof(HitLabel), null, propertyChanged: (b, _, s) => ((HitLabel)b).Make((string?)s ?? ""));
    public string? Snippet { get => (string?)GetValue(SnippetProperty); set => SetValue(SnippetProperty, value); }

    void Make(string s)
    {
        var f = new FormattedString();
        foreach (var part in s.Split(SearchHit.HitStart))
        {
            int end = part.IndexOf(SearchHit.HitEnd);
            if (end > 0)
            {
                var hit = new Span { Text = part[..end] };
                hit.SetDynamicResource(Span.BackgroundColorProperty, "Mark");
                hit.SetDynamicResource(Span.TextColorProperty, "Ink"); // else black, also on the dark mark of the dark theme
                f.Spans.Add(hit);
            }
            if (part.Length > end + 1) f.Spans.Add(new() { Text = part[(end + 1)..] });
        }
        FormattedText = f;
    }
}

static class TextSetup
{
    public static void Setup() => LabelHandler.Mapper.AppendToMapping("Font", (h, v) =>
    {
        // Windows uses semibold for titles. MAUI knows only bold.
        if (v.Font.Weight == FontWeight.Bold) h.PlatformView.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        if (v is SelectableLabel) h.PlatformView.IsTextSelectionEnabled = true;
    });
}
