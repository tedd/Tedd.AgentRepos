using Microsoft.Maui.Layouts;

namespace AgentRepos.App.Controls;

/// <summary>
/// The cells of a table row, from left to right. A cell has a fixed width, its own width, or a share of the rest. A cell can go away when the row is narrow.
/// The title row and the rows of a list use the same numbers, so the columns are in line.
/// </summary>
public sealed class Cells : Layout
{
    /// <summary>"96", "Auto" or "*".</summary>
    public static readonly BindableProperty SizeProperty = BindableProperty.CreateAttached("Size", typeof(GridLength), typeof(Cells), GridLength.Auto, propertyChanged: OnCellChanged);
    /// <summary>The cell is visible when the row has at least this width. Do not bind IsVisible of such a cell; put the element into a Grid.</summary>
    public static readonly BindableProperty FromProperty = BindableProperty.CreateAttached("From", typeof(double), typeof(Cells), 0d);
    public static readonly BindableProperty SpacingProperty = BindableProperty.Create(nameof(Spacing), typeof(double), typeof(Cells), 10d, propertyChanged: (b, _, _) => ((Cells)b).InvalidateMeasure());

    public static GridLength GetSize(BindableObject b) => (GridLength)b.GetValue(SizeProperty);
    public static void SetSize(BindableObject b, GridLength v) => b.SetValue(SizeProperty, v);
    public static double GetFrom(BindableObject b) => (double)b.GetValue(FromProperty);
    public static void SetFrom(BindableObject b, double v) => b.SetValue(FromProperty, v);
    public double Spacing { get => (double)GetValue(SpacingProperty); set => SetValue(SpacingProperty, value); }

    /// <summary>"Text size" in the accessibility settings of Windows: 1 to 2.25. The texts grow with it, so the columns do too.</summary>
    public static double TextScale { get; } = Math.Max(1, new Windows.UI.ViewManagement.UISettings().TextScaleFactor);

    static void OnCellChanged(BindableObject b, object _, object __) => ((b as Element)?.Parent as Cells)?.InvalidateMeasure();

    protected override void OnSizeAllocated(double width, double height)
    {
        base.OnSizeAllocated(width, height);
        foreach (var c in Children) if (c is View v && GetFrom(v) is > 0 and var from) v.IsVisible = width >= from * TextScale;
    }

    protected override ILayoutManager CreateLayoutManager() => new Manager(this);

    sealed class Manager(Cells row) : ILayoutManager
    {
        double[] _widths = [];

        public Size Measure(double widthConstraint, double heightConstraint)
        {
            var pad = row.Padding;
            _widths = new double[row.Count];
            double used = 0, shares = 0, height = 0;
            int n = 0;
            for (int i = 0; i < row.Count; i++)
            {
                if (row[i].Visibility == Visibility.Collapsed) continue;
                n++;
                var size = GetSize((BindableObject)row[i]);
                if (size.IsStar) { shares += size.Value; continue; }
                double fix = size.Value * TextScale;
                var s = row[i].Measure(size.IsAuto ? double.PositiveInfinity : fix, heightConstraint);
                used += _widths[i] = size.IsAuto ? s.Width : fix;
                height = Math.Max(height, s.Height);
            }
            used += pad.HorizontalThickness + row.Spacing * Math.Max(0, n - 1);
            for (int i = 0; i < row.Count; i++)
            {
                if (row[i].Visibility == Visibility.Collapsed || GetSize((BindableObject)row[i]) is not { IsStar: true } size) continue;
                double w = double.IsInfinity(widthConstraint) ? double.PositiveInfinity : Math.Max(0, widthConstraint - used) * size.Value / shares;
                var s = row[i].Measure(w, heightConstraint);
                _widths[i] = double.IsInfinity(w) ? s.Width : w;
                height = Math.Max(height, s.Height);
            }
            double total = double.IsInfinity(widthConstraint) ? used + row.Select((c, i) => GetSize((BindableObject)c).IsStar ? _widths[i] : 0).Sum() : widthConstraint;
            height += pad.VerticalThickness;
            return new(total, row.HeightRequest >= 0 ? row.HeightRequest : Math.Max(height, row.MinimumHeightRequest));
        }

        public Size ArrangeChildren(Rect bounds)
        {
            var pad = row.Padding;
            // The last measure can be older than a cell that came or went.
            if (_widths.Length != row.Count) Measure(bounds.Width, bounds.Height);
            double x = bounds.X + pad.Left;
            for (int i = 0; i < row.Count; i++)
            {
                if (row[i].Visibility == Visibility.Collapsed) continue;
                row[i].Arrange(new(x, bounds.Y + pad.Top, _widths[i], Math.Max(0, bounds.Height - pad.VerticalThickness)));
                x += _widths[i] + row.Spacing;
            }
            return bounds.Size;
        }
    }
}
