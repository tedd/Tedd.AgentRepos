using Microsoft.Maui.Layouts;

namespace AgentRepos.App.Controls;

/// <summary>Puts its children beside each other and begins a new line when the width is used. A child that needs more than one line gets the full width.</summary>
public sealed class Flow : Layout
{
    public static readonly BindableProperty SpacingProperty = BindableProperty.Create(nameof(Spacing), typeof(double), typeof(Flow), 8d, propertyChanged: (b, _, _) => ((Flow)b).InvalidateMeasure());
    public static readonly BindableProperty LineSpacingProperty = BindableProperty.Create(nameof(LineSpacing), typeof(double), typeof(Flow), 3d, propertyChanged: (b, _, _) => ((Flow)b).InvalidateMeasure());

    public double Spacing { get => (double)GetValue(SpacingProperty); set => SetValue(SpacingProperty, value); }
    public double LineSpacing { get => (double)GetValue(LineSpacingProperty); set => SetValue(LineSpacingProperty, value); }

    protected override ILayoutManager CreateLayoutManager() => new Manager(this);

    sealed class Manager(Flow flow) : ILayoutManager
    {
        public Size Measure(double widthConstraint, double heightConstraint)
        {
            double width = Math.Max(0, widthConstraint - flow.Padding.HorizontalThickness);
            foreach (var c in flow) if (c.Visibility != Visibility.Collapsed) c.Measure(width, double.PositiveInfinity);
            var size = Place(width, null);
            return new(size.Width + flow.Padding.HorizontalThickness, size.Height + flow.Padding.VerticalThickness);
        }

        public Size ArrangeChildren(Rect bounds)
        {
            Place(bounds.Width - flow.Padding.HorizontalThickness, new(bounds.X + flow.Padding.Left, bounds.Y + flow.Padding.Top));
            return bounds.Size;
        }

        /// <param name="at">Null: only the size is needed.</param>
        Size Place(double width, Point? at)
        {
            var line = new List<IView>();
            double x = 0, y = 0, height = 0, widest = 0;
            void EndLine()
            {
                double left = 0;
                foreach (var c in line)
                {
                    var s = c.DesiredSize;
                    if (at is { } p) c.Arrange(new(p.X + left, p.Y + y + (height - s.Height) / 2, Math.Min(s.Width, width), s.Height));
                    left += s.Width + flow.Spacing;
                }
                widest = Math.Max(widest, x);
                y += height + flow.LineSpacing;
                x = height = 0;
                line.Clear();
            }
            foreach (var c in flow)
            {
                var s = c.DesiredSize;
                if (c.Visibility == Visibility.Collapsed || s.Width == 0) continue;
                // The width of the screen has whole points, the width of a text has not.
                if (line.Count > 0 && x + flow.Spacing + s.Width > width + 0.5) EndLine();
                x += s.Width + (line.Count > 0 ? flow.Spacing : 0);
                height = Math.Max(height, s.Height);
                line.Add(c);
            }
            if (line.Count > 0) EndLine();
            return new(Math.Min(widest, width), Math.Max(0, y - flow.LineSpacing));
        }
    }
}
