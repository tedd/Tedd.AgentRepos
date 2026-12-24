using Microsoft.Maui.Layouts;

namespace AgentRepos.App.Controls;

/// <summary>Boxes beside each other. They have the same width, and in a row the same height. All are in one row; with less space there are two in each row, or one.</summary>
public sealed class Tiles : Layout
{
    const double Gap = 12, OneRowFrom = 780, TwoFrom = 410;

    protected override ILayoutManager CreateLayoutManager() => new Manager(this);

    sealed class Manager(Tiles tiles) : ILayoutManager
    {
        List<IView[]> Rows(double width)
        {
            var shown = tiles.Where(c => c.Visibility != Visibility.Collapsed).ToList();
            return [.. shown.Chunk(width >= OneRowFrom ? Math.Max(1, shown.Count) : width >= TwoFrom ? 2 : 1)];
        }

        static double Cell(double width, List<IView[]> rows) => (width - Gap * (rows[0].Length - 1)) / rows[0].Length;

        public Size Measure(double width, double height)
        {
            var rows = Rows(width);
            if (rows.Count == 0) return new(width, 0);
            double cell = Cell(width, rows);
            return new(width, rows.Sum(r => r.Max(c => c.Measure(cell, double.PositiveInfinity).Height)) + Gap * (rows.Count - 1));
        }

        public Size ArrangeChildren(Rect bounds)
        {
            var rows = Rows(bounds.Width);
            double y = bounds.Y;
            foreach (var r in rows)
            {
                double cell = Cell(bounds.Width, rows), high = r.Max(c => c.DesiredSize.Height), x = bounds.X;
                foreach (var c in r) { c.Arrange(new(x, y, cell, high)); x += cell + Gap; }
                y += high + Gap;
            }
            return bounds.Size;
        }
    }
}
