using Microsoft.Maui.Layouts;

namespace AgentRepos.App.Controls;

/// <summary>A text and what stands after it, for example badges. The text becomes shorter when there is not enough room for all.</summary>
public sealed class TitleLine : Layout
{
    public static readonly BindableProperty MarksProperty = BindableProperty.Create(nameof(Marks), typeof(Marks), typeof(TitleLine), null, propertyChanged: (b, _, v) => ((TitleLine)b).SetMarks(((Marks?)v)?.Items ?? []));
    /// <summary>The badges at the end.</summary>
    public Marks? Marks { get => (Marks?)GetValue(MarksProperty); set => SetValue(MarksProperty, value); }
    public double Spacing { get; set; } = 7;

    readonly List<Badge> _badges = [];

    // A list uses its rows again and again, and most rows have no badge. So a badge is made at its first use and then stays.
    void SetMarks(IReadOnlyList<Mark> marks)
    {
        while (_badges.Count < marks.Count) { _badges.Add(new()); Children.Add(_badges[^1]); }
        for (int i = 0; i < _badges.Count; i++)
        {
            var b = _badges[i];
            b.IsVisible = i < marks.Count;
            if (!b.IsVisible) continue;
            (b.Text, b.Icon, b.Kind) = (marks[i].Text, marks[i].Icon, marks[i].Kind);
            ToolTipProperties.SetText(b, marks[i].Tip!);
        }
    }

    protected override ILayoutManager CreateLayoutManager() => new Manager(this);

    sealed class Manager(TitleLine line) : ILayoutManager
    {
        public Size Measure(double widthConstraint, double heightConstraint)
        {
            double rest = 0, height = 0;
            foreach (var c in line.Skip(1).Where(c => c.Visibility != Visibility.Collapsed))
            {
                var s = c.Measure(double.PositiveInfinity, heightConstraint);
                rest += s.Width + line.Spacing;
                height = Math.Max(height, s.Height);
            }
            var first = line[0].Measure(Math.Max(0, widthConstraint - rest), heightConstraint);
            return new(Math.Min(widthConstraint, first.Width + rest), Math.Max(height, first.Height));
        }

        public Size ArrangeChildren(Rect bounds)
        {
            double rest = line.Skip(1).Where(c => c.Visibility != Visibility.Collapsed).Sum(c => c.DesiredSize.Width + line.Spacing), x = bounds.X;
            for (int i = 0; i < line.Count; i++)
            {
                if (line[i].Visibility == Visibility.Collapsed) continue;
                double w = i == 0 ? Math.Min(line[0].DesiredSize.Width, Math.Max(0, bounds.Width - rest)) : line[i].DesiredSize.Width;
                line[i].Arrange(new(x, bounds.Y, w, bounds.Height));
                x += w + line.Spacing;
            }
            return bounds.Size;
        }
    }
}
