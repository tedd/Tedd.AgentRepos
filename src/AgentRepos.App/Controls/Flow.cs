using Microsoft.Maui.Layouts;

namespace AgentRepos.App.Controls;

/// <summary>Places its children like words: from left to right, and in the next line when there is no room. A child that is wider than a line gets the full line. Each child has the height of its line, so its VerticalOptions work.</summary>
public sealed class Flow : Layout
{
    public double Spacing { get; set; } = 6;

    protected override ILayoutManager CreateLayoutManager() => new Manager(this);

    sealed class Manager(Flow flow) : ILayoutManager
    {
        readonly List<(IView View, Rect Place)> _line = [];

        public Size Measure(double widthConstraint, double heightConstraint) => Place(widthConstraint, v => v.Measure(widthConstraint, double.PositiveInfinity), null);

        public Size ArrangeChildren(Rect bounds)
        {
            Place(bounds.Width, v => new(Math.Min(v.DesiredSize.Width, bounds.Width), v.DesiredSize.Height), (v, r) => v.Arrange(r.Offset(bounds.Location)));
            return bounds.Size;
        }

        Size Place(double width, Func<IView, Size> sizeOf, Action<IView, Rect>? arrange)
        {
            double x = 0, y = 0, widest = 0, high = 0;
            void EndLine()
            {
                foreach (var (v, r) in _line) arrange?.Invoke(v, r with { Y = y, Height = high });
                _line.Clear();
                widest = Math.Max(widest, x);
                (x, y, high) = (0, y + high, 0);
            }
            foreach (var v in flow)
            {
                if (v.Visibility == Visibility.Collapsed) continue;
                var s = sizeOf(v);
                if (x > 0 && x + flow.Spacing + s.Width > width + 0.5) EndLine();
                if (x > 0) x += flow.Spacing;
                _line.Add((v, new(x, 0, s.Width, 0)));
                x += s.Width;
                high = Math.Max(high, s.Height);
            }
            if (_line.Count > 0) EndLine();
            return new(widest, y);
        }
    }
}
