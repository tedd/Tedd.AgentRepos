using Microsoft.Maui.Layouts;

namespace AgentRepos.App.Controls;

/// <summary>Two parts of the same width next to each other. In a narrow place the second part is below the first one.</summary>
public sealed class Halves : Layout
{
    public const double Narrow = 340;
    const double Gap = 12, GapBelow = 6;

    protected override ILayoutManager CreateLayoutManager() => new Manager(this);

    sealed class Manager(Halves parts) : ILayoutManager
    {
        IReadOnlyList<IView> Shown => [.. parts.Where(c => c.Visibility != Visibility.Collapsed)];

        public Size Measure(double widthConstraint, double heightConstraint)
        {
            var shown = Shown;
            bool below = widthConstraint < Narrow;
            double width = below || shown.Count < 2 ? widthConstraint : (widthConstraint - Gap) / 2;
            var heights = shown.Select(c => c.Measure(width, double.PositiveInfinity).Height).ToList();
            return new(widthConstraint, heights.Count == 0 ? 0 : below ? heights.Sum() + GapBelow * (heights.Count - 1) : heights.Max());
        }

        public Size ArrangeChildren(Rect bounds)
        {
            var shown = Shown;
            if (bounds.Width < Narrow)
            {
                double y = bounds.Y + Math.Max(0, (bounds.Height - shown.Sum(c => c.DesiredSize.Height) - GapBelow * (shown.Count - 1)) / 2);
                foreach (var c in shown) { c.Arrange(new(bounds.X, y, bounds.Width, c.DesiredSize.Height)); y += c.DesiredSize.Height + GapBelow; }
                return bounds.Size;
            }
            double width = shown.Count < 2 ? bounds.Width : (bounds.Width - Gap) / 2;
            for (int i = 0; i < shown.Count; i++) shown[i].Arrange(new(bounds.X + i * (width + Gap), bounds.Y, width, bounds.Height));
            return bounds.Size;
        }
    }
}
