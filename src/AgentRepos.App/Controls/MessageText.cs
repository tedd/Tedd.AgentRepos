using Microsoft.Maui.Handlers;
using Microsoft.Maui.Platform;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using LinearGradientBrush = Microsoft.UI.Xaml.Media.LinearGradientBrush;
using SolidColorBrush = Microsoft.UI.Xaml.Media.SolidColorBrush;
using W = Microsoft.UI.Xaml;
using WC = Microsoft.UI.Xaml.Controls;
using WPath = Microsoft.UI.Xaml.Shapes.Path;

namespace AgentRepos.App.Controls;

/// <param name="Parts">What is shown. Made outside of the thread of the window, because a long text needs some time.</param>
/// <param name="Cut">There is more text than <paramref name="Parts"/> have.</param>
public sealed record MessageBody(IReadOnlyList<MessagePart> Parts, bool Cut);

/// <param name="Text">The text as the agent stored it, for the copy.</param>
/// <param name="Words">The words of the search, with spaces between them. They get a mark.</param>
/// <param name="Own">The user wrote it: the text stands on a field.</param>
/// <param name="Hit">The search found this message: the text has a frame.</param>
public sealed record MessageItem(string Who, string When, string Text, MessageBody Body, string Words, bool Own, bool Hit) { public override string ToString() => Who + ", " + When; }

/// <summary>One message of a chat: who, when, and the text with its format. The user can select and copy it.</summary>
public sealed class MessageText : View
{
    public static readonly BindableProperty ItemProperty = BindableProperty.Create(nameof(Item), typeof(MessageItem), typeof(MessageText));
    public MessageItem? Item { get => (MessageItem?)GetValue(ItemProperty); set => SetValue(ItemProperty, value); }

    /// <summary>The user wants the whole text of a message that is cut.</summary>
    public event EventHandler? AllWanted;
    internal void WantAll() => AllWanted?.Invoke(this, EventArgs.Empty);
}

/// <summary>All parts are controls of WinUI. A chat has some thousand of them, and those of MAUI need much more time.</summary>
sealed class MessageTextHandler() : ViewHandler<MessageText, WC.Grid>(Map)
{
    const double MaxWidth = 860, CutHeight = 420, Gap = 9, Indent = 22, TextSize = 13.5, CodeSize = 12.5;
    const int MaxMarks = 500;

    static readonly PropertyMapper<MessageText, MessageTextHandler> Map = new(ViewMapper) { [nameof(MessageText.Item)] = (h, v) => h.Show(v.Item) };

    /// <summary>A text in which words can be marked. <paramref name="Start"/> is its position in the control.</summary>
    sealed record Piece(W.FrameworkElement Control, IList<TextHighlighter> Highlighters, InlineCollection Inlines, int Start, string Text);

    readonly Run _who = new() { FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = ChatBrushes.Of("Ink") }, _when = new();
    readonly WC.Border _box = new() { CornerRadius = new(8) };
    readonly WPath _copyIcon = Draw.NewPath(14);
    readonly List<Piece> _pieces = [];
    readonly List<(Piece In, int At, TextHighlighter Mark)> _marks = [];
    MessageItem? _shown;
    /// <summary>The field below a word of code. It must be visible on the field of the user's messages too.</summary>
    string _codeField = "";

    protected override WC.Grid CreatePlatformView()
    {
        var head = new WC.TextBlock { FontSize = 12, Foreground = ChatBrushes.Of("Ink2"), Margin = new(0, 0, 0, 4), Inlines = { _who, _when } };
        W.Automation.AutomationProperties.SetHeadingLevel(head, W.Automation.Peers.AutomationHeadingLevel.Level3);
        WC.Grid.SetRow(_box, 1);
        var copy = NewCopy();
        var all = new WC.Grid { ColumnDefinitions = { new() { MaxWidth = MaxWidth } }, RowDefinitions = { new() { Height = W.GridLength.Auto }, new() }, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), Children = { head, _box, copy } };
        all.PointerEntered += (_, _) => copy.Opacity = 1;
        all.PointerExited += (_, _) => copy.Opacity = 0;
        return all;
    }

    /// <summary>The mouse can select the text of one part, for example of a table. This button takes all of the message. It is visible below the mouse and with the focus.</summary>
    WC.Button NewCopy()
    {
        Draw.SetPicture(_copyIcon, "copy");
        _copyIcon.Stroke = ChatBrushes.Of("Ink2");
        var copy = new WC.Button { Content = new WC.Grid { Width = 14, Height = 14, Children = { _copyIcon } }, Padding = new(5, 3, 5, 3), Margin = new(0, -4, 0, 0), Background = null, BorderThickness = new(0), HorizontalAlignment = W.HorizontalAlignment.Right, VerticalAlignment = W.VerticalAlignment.Top, Opacity = 0 };
        W.Automation.AutomationProperties.SetName(copy, "Copy this message");
        WC.ToolTipService.SetToolTip(copy, "Copy this message");
        copy.GotFocus += (_, _) => copy.Opacity = 1;
        copy.LostFocus += (_, _) => copy.Opacity = 0;
        copy.Click += async (_, _) =>
        {
            try { await Clipboard.Default.SetTextAsync(_shown!.Text); }
            catch (System.Runtime.InteropServices.COMException e) { AppLog.Warn("chats", "The clipboard is not free: " + e.Message); return; }
            Draw.SetPicture(_copyIcon, "check");
            await Task.Delay(1500);
            Draw.SetPicture(_copyIcon, "copy");
        };
        return copy;
    }

    void Show(MessageItem? next)
    {
        if (next is null || next == _shown) return;
        var before = _shown;
        _shown = next;
        _who.Text = next.Who;
        _when.Text = "   " + next.When;
        _box.Background = next.Own ? ChatBrushes.Of("InfoBg") : null;
        _box.BorderBrush = next.Hit ? ChatBrushes.Of("Accent") : null;
        _box.BorderThickness = new(next.Hit ? 2 : 0);
        _box.Padding = next.Own ? new(13, 9, 13, 10) : next.Hit ? new(10, 6, 10, 7) : new(0);
        if (before?.Body != next.Body) { Make(next); Mark(next.Words); }
        else if (before.Words != next.Words) Mark(next.Words);
        VirtualView.InvalidateMeasure();
    }

    void Make(MessageItem m)
    {
        _pieces.Clear();
        _marks.Clear();
        _codeField = m.Own ? "LineStrong" : "InfoBg";
        var body = Stack(m.Body.Parts, "Ink");
        if (m.Body.Cut)
        {
            var more = new WC.HyperlinkButton { Content = "Show the whole message", Padding = new(4, 2, 4, 3), Margin = new(-4, 4, 0, 0), FontSize = 13, Foreground = ChatBrushes.Of("Accent") };
            more.Click += (_, _) => VirtualView?.WantAll();
            var fade = new WC.Border { Height = 80, VerticalAlignment = W.VerticalAlignment.Bottom, IsHitTestVisible = false, Background = ChatBrushes.Fade(m.Own ? "InfoBg" : "Surface", false) };
            body = new WC.StackPanel { Children = { new WC.Grid { MaxHeight = CutHeight, Children = { body, fade } }, more } };
        }
        _box.Child = body;
    }

    // ---------- parts ----------

    /// <summary>Texts that follow each other are in one control, so the user can select over them.</summary>
    W.FrameworkElement Stack(IReadOnlyList<MessagePart> parts, string ink)
    {
        var all = new List<W.FrameworkElement>();
        for (int i = 0; i < parts.Count; i++)
        {
            if (parts[i] is TextPart)
            {
                int from = i;
                while (i + 1 < parts.Count && parts[i + 1] is TextPart) i++;
                all.Add(Text(parts.Skip(from).Take(i + 1 - from).Cast<TextPart>(), ink));
                continue;
            }
            W.FrameworkElement e = parts[i] switch
            {
                CodePart c => Code(c),
                TablePart t => Table(t, ink),
                QuotePart q => new WC.Border { BorderBrush = ChatBrushes.Of("LineStrong"), BorderThickness = new(3, 0, 0, 0), Padding = new(11, 0, 0, 0), Child = Stack(q.Parts, "Ink2") },
                _ => new WC.Border { Height = 1, Background = ChatBrushes.Of("LineStrong"), Margin = new(0, 4, 0, 4) }
            };
            if (parts[i].Level > 0) e.Margin = new(parts[i].Level * Indent, 0, 0, 0);
            all.Add(e);
        }
        if (all.Count == 1) return all[0];
        var stack = new WC.StackPanel { Spacing = Gap };
        foreach (var e in all) stack.Children.Add(e);
        return stack;
    }

    WC.RichTextBlock Text(IEnumerable<TextPart> parts, string ink)
    {
        var block = new WC.RichTextBlock { FontSize = TextSize, LineHeight = 20, Foreground = ChatBrushes.Of(ink), IsTextSelectionEnabled = true };
        int at = 0;
        foreach (var t in parts)
        {
            // The marker stands to the left of the text, also of its second line.
            var marker = t.Marker is null ? null : t.Marker + " ";
            var p = new Paragraph { Margin = new(t.Level * Indent, t.Heading > 0 && at > 0 ? 5 : 0, 0, t.Tight ? 2 : t.Heading > 0 ? 5 : Gap), TextIndent = marker is null ? 0 : -MarkerWidth(marker) };
            if (t.Heading > 0) { p.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold; p.FontSize = t.Heading < 3 ? 16 : 14; p.LineHeight = t.Heading < 3 ? 23 : 20; }
            if (marker is not null) p.Inlines.Add(new Run { Text = marker, FontFamily = FontOf(marker) });
            Fill(block.TextHighlighters, p.Inlines, t.Runs, at + (marker?.Length ?? 0));
            _pieces.Add(new(block, block.TextHighlighters, p.Inlines, at, marker + string.Concat(t.Runs.Select(r => r.Text))));
            at += _pieces[^1].Text.Length;
            block.Blocks.Add(p);
        }
        var last = block.Blocks[^1];
        last.Margin = last.Margin with { Bottom = 0 };
        return block;
    }

    static readonly Dictionary<string, double> MarkerWidths = [];
    /// <summary>Without this font the box of a task is a coloured emoji.</summary>
    static readonly FontFamily Boxes = new("Segoe UI Symbol");

    static FontFamily FontOf(string marker) => marker[0] is '☑' or '☐' ? Boxes : FontFamily.XamlAutoFontFamily;

    static double MarkerWidth(string marker)
    {
        if (MarkerWidths.TryGetValue(marker, out var known)) return known;
        // The space at the end has a width only when something follows it.
        return MarkerWidths[marker] = Width(marker + "|") - Width("|");
        double Width(string s)
        {
            var t = new WC.TextBlock { FontSize = TextSize, FontFamily = FontOf(marker), Text = s };
            t.Measure(new(double.PositiveInfinity, double.PositiveInfinity));
            return t.DesiredSize.Width;
        }
    }

    void Fill(IList<TextHighlighter> highlighters, InlineCollection to, IReadOnlyList<TextRun> runs, int at)
    {
        TextHighlighter? code = null;
        for (int i = 0; i < runs.Count; i++)
        {
            var r = runs[i];
            if (r.Style.HasFlag(RunStyle.Code) && r.Url is null)
            {
                if (code is null) highlighters.Add(code = new() { Background = ChatBrushes.Of(_codeField), Foreground = ChatBrushes.Of("Ink") });
                code.Ranges.Add(new(at, r.Text.Length));
            }
            at += r.Text.Length;
            if (r.Url is not { } url) { to.Add(NewRun(r)); continue; }
            var link = new Hyperlink { Foreground = ChatBrushes.Of("Accent"), Inlines = { NewRun(r) } };
            for (; i + 1 < runs.Count && runs[i + 1].Url == url; i++) { link.Inlines.Add(NewRun(runs[i + 1])); at += runs[i + 1].Text.Length; }
            link.Click += (_, _) => Desktop.OpenUrl(url);
            // The label can say something else than the address.
            WC.ToolTipService.SetToolTip(link, url);
            to.Add(link);
        }
    }

    static Run NewRun(TextRun r)
    {
        var run = new Run { Text = r.Text };
        if (r.Style.HasFlag(RunStyle.Bold)) run.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        if (r.Style.HasFlag(RunStyle.Italic)) run.FontStyle = Windows.UI.Text.FontStyle.Italic;
        if (r.Style.HasFlag(RunStyle.Strike)) run.TextDecorations = Windows.UI.Text.TextDecorations.Strikethrough;
        if (r.Style.HasFlag(RunStyle.Code)) { run.FontFamily = Mono; run.FontSize = CodeSize; }
        return run;
    }

    static readonly FontFamily Mono = new("Cascadia Mono, Consolas");

    WC.Border Code(CodePart c)
    {
        var text = new WC.TextBlock { FontFamily = Mono, FontSize = CodeSize, LineHeight = 18, Foreground = ChatBrushes.Of("Ink"), IsTextSelectionEnabled = true, Padding = new(12, 9, 12, 10) };
        text.Inlines.Add(new Run { Text = c.Text });
        _pieces.Add(new(text, text.TextHighlighters, text.Inlines, 0, c.Text));
        return new() { Background = ChatBrushes.Of("Page"), BorderBrush = ChatBrushes.Of("Line"), BorderThickness = new(1), CornerRadius = new(7), Child = new SideBox(text, "Page") };
    }

    WC.Border Table(TablePart t, string ink)
    {
        var table = new TablePanel(t.Columns.Count);
        for (int r = 0; r < t.Rows.Count; r++)
            for (int c = 0; c < t.Columns.Count; c++)
            {
                var runs = c < t.Rows[r].Count ? t.Rows[r][c] : [];
                var cell = new WC.TextBlock { FontSize = 13, LineHeight = 19, Foreground = ChatBrushes.Of(ink), IsTextSelectionEnabled = true, TextWrapping = W.TextWrapping.Wrap, Padding = new(11, 5, 11, 6) };
                if (r == 0) cell.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
                cell.TextAlignment = t.Columns[c] switch { CellAlign.Center => W.TextAlignment.Center, CellAlign.End => W.TextAlignment.Right, _ => W.TextAlignment.Left };
                Fill(cell.TextHighlighters, cell.Inlines, runs, 0);
                _pieces.Add(new(cell, cell.TextHighlighters, cell.Inlines, 0, string.Concat(runs.Select(x => x.Text))));
                table.Children.Add(cell);
            }
        for (int r = 1; r < t.Rows.Count; r++) table.Children.Add(new WC.Border { Background = ChatBrushes.Of("Line") });
        return new() { BorderBrush = ChatBrushes.Of("Line"), BorderThickness = new(1), CornerRadius = new(7), HorizontalAlignment = W.HorizontalAlignment.Left, Child = new SideBox(table, _shown!.Own ? "InfoBg" : "Surface") };
    }

    // ---------- marks of the search ----------

    void Mark(string words)
    {
        foreach (var (p, _, m) in _marks) p.Highlighters.Remove(m);
        _marks.Clear();
        var list = words.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (list.Length == 0) return;
        int count = 0;
        foreach (var p in _pieces)
        {
            TextHighlighter? mark = null;
            int first = int.MaxValue;
            foreach (var w in list)
                for (int i = p.Text.IndexOf(w, StringComparison.OrdinalIgnoreCase); i >= 0 && count < MaxMarks; i = p.Text.IndexOf(w, i + w.Length, StringComparison.OrdinalIgnoreCase), count++)
                {
                    mark ??= new() { Background = ChatBrushes.Of("Mark"), Foreground = ChatBrushes.Of("Ink") };
                    mark.Ranges.Add(new(p.Start + i, w.Length));
                    first = Math.Min(first, i);
                }
            if (mark is null) continue;
            p.Highlighters.Add(mark);
            _marks.Add((p, first, mark));
        }
    }

    /// <summary>The distance from the top of the message to the first marked word. 0 when no word has a mark.</summary>
    public double FirstMark()
    {
        if (_marks.Count == 0) return 0;
        var (p, at, _) = _marks[0];
        foreach (var run in p.Inlines.SelectMany(i => i is Hyperlink h ? h.Inlines.OfType<Run>() : i is Run r ? [r] : []))
        {
            if (at < run.Text.Length) return p.Control.TransformToVisual(PlatformView).TransformPoint(new(0, run.ContentStart.GetPositionAtOffset(at, LogicalDirection.Forward).GetCharacterRect(LogicalDirection.Forward).Y)).Y;
            at -= run.Text.Length;
        }
        return 0;
    }
}

/// <summary>Colours that all messages share. A change of the theme changes them here, and the messages stay as they are.</summary>
static class ChatBrushes
{
    static readonly Dictionary<string, SolidColorBrush> All = [];
    static readonly Dictionary<(string Name, bool Side), LinearGradientBrush> Fades = [];

    static ChatBrushes() => Application.Current!.RequestedThemeChanged += (_, _) =>
    {
        foreach (var (name, b) in All) b.Color = Colour(name);
        foreach (var (k, b) in Fades) (b.GradientStops[0].Color, b.GradientStops[1].Color) = Ends(k.Name);
    };

    static Windows.UI.Color Colour(string name) => ((Color)Application.Current!.Resources[name]).ToWindowsColor();
    static (Windows.UI.Color, Windows.UI.Color) Ends(string name) => (Colour(name) with { A = 0 }, Colour(name));

    public static SolidColorBrush Of(string name) => All.TryGetValue(name, out var b) ? b : All[name] = new(Colour(name));

    /// <summary>From nothing to the colour, to the bottom or to the right side.</summary>
    public static LinearGradientBrush Fade(string name, bool side)
    {
        if (Fades.TryGetValue((name, side), out var b)) return b;
        var (from, to) = Ends(name);
        return Fades[(name, side)] = new() { StartPoint = new(0, 0), EndPoint = side ? new(1, 0) : new(0, 1), GradientStops = { new() { Color = from }, new() { Color = to, Offset = 1 } } };
    }
}

/// <summary>Content that can be wider than the message. Only then it gets a box that scrolls sideways, because such a box needs more time than all the rest of a message.</summary>
sealed partial class SideBox : WC.Panel
{
    readonly W.FrameworkElement _content;
    readonly string _field;
    WC.ScrollViewer? _scroll;
    /// <summary>Windows shows the scroll bar only below the mouse. This tells that there is more.</summary>
    WC.Border? _more;

    /// <param name="field">The name of the colour behind the content.</param>
    public SideBox(W.FrameworkElement content, string field) { (_content, _field) = (content, field); Children.Add(content); }

    protected override Windows.Foundation.Size MeasureOverride(Windows.Foundation.Size room)
    {
        if (_content is TablePanel t && t.Room != room.Width) { t.Room = room.Width; t.InvalidateMeasure(); }
        if (_scroll is null)
        {
            _content.Measure(new(double.PositiveInfinity, room.Height));
            if (_content.DesiredSize.Width <= room.Width) return _content.DesiredSize;
            Children.Clear();
            Children.Add(_scroll = NewScroll());
            Children.Add(_more = new() { Width = 28, HorizontalAlignment = W.HorizontalAlignment.Right, IsHitTestVisible = false, Background = ChatBrushes.Fade(_field, true) });
            _scroll.ViewChanged += (_, _) => ShowMore();
        }
        foreach (var c in Children) c.Measure(room);
        return _scroll.DesiredSize;
    }

    protected override Windows.Foundation.Size ArrangeOverride(Windows.Foundation.Size size)
    {
        foreach (var c in Children) c.Arrange(new(0, 0, size.Width, size.Height));
        if (_scroll is not null) ShowMore();
        return size;
    }

    void ShowMore() => _more!.Opacity = Math.Clamp((_scroll!.ScrollableWidth - _scroll.HorizontalOffset) / 28, 0, 1);

    WC.ScrollViewer NewScroll()
    {
        var scroll = new WC.ScrollViewer
        {
            Content = _content, HorizontalScrollBarVisibility = WC.ScrollBarVisibility.Auto, HorizontalScrollMode = WC.ScrollMode.Auto,
            VerticalScrollBarVisibility = WC.ScrollBarVisibility.Disabled, VerticalScrollMode = WC.ScrollMode.Disabled
        };
        // A box that can only go sideways would take the wheel, and the chat would stop below the mouse. In this mode it lets the wheel go up to the chat.
        _content.PointerWheelChanged += (_, e) => scroll.HorizontalScrollMode =
            e.GetCurrentPoint(null).Properties.IsHorizontalMouseWheel || e.KeyModifiers.HasFlag(Windows.System.VirtualKeyModifiers.Shift) ? WC.ScrollMode.Auto : WC.ScrollMode.Disabled;
        return scroll;
    }
}

/// <summary>The cells of a table, row after row, and then the lines between the rows.</summary>
sealed partial class TablePanel(int columns) : WC.Panel
{
    const double LeastColumn = 110;
    double[] _widths = [], _heights = [];

    public double Room { get; set; } = double.PositiveInfinity;

    protected override Windows.Foundation.Size MeasureOverride(Windows.Foundation.Size _)
    {
        // Rows * columns cells and rows - 1 lines.
        int rows = (Children.Count + 1) / (columns + 1), cells = rows * columns;
        _widths = new double[columns];
        _heights = new double[rows];
        for (int i = 0; i < cells; i++)
        {
            Children[i].Measure(new(double.PositiveInfinity, double.PositiveInfinity));
            _widths[i % columns] = Math.Max(_widths[i % columns], Math.Ceiling(Children[i].DesiredSize.Width));
        }
        TableWidths.Fit(_widths, Room, LeastColumn);
        for (int i = 0; i < cells; i++)
        {
            if (Children[i].DesiredSize.Width > _widths[i % columns]) Children[i].Measure(new(_widths[i % columns], double.PositiveInfinity));
            _heights[i / columns] = Math.Max(_heights[i / columns], Children[i].DesiredSize.Height);
        }
        for (int i = cells; i < Children.Count; i++) Children[i].Measure(new(_widths.Sum(), 1));
        return new(_widths.Sum(), _heights.Sum());
    }

    protected override Windows.Foundation.Size ArrangeOverride(Windows.Foundation.Size size)
    {
        double y = 0;
        for (int r = 0; r < _heights.Length; y += _heights[r++])
        {
            double x = 0;
            for (int c = 0; c < columns; x += _widths[c++]) Children[r * columns + c].Arrange(new(x, y, _widths[c], _heights[r]));
            if (r > 0) Children[_heights.Length * columns + r - 1].Arrange(new(0, y, size.Width, 1));
        }
        return size;
    }
}
