using System.Globalization;
using System.Text;
using Microsoft.Maui.Handlers;
using W = Microsoft.UI.Xaml;
using WC = Microsoft.UI.Xaml.Controls;

namespace AgentRepos.App.Controls;

/// <summary>The left side of a row in a tree: the connector lines, and the arrow that opens and closes the row. The arrow keys do the same, see <see cref="RowsView.LineOpened"/>.</summary>
public sealed class TreeLines : View
{
    /// <summary>The width of one level.</summary>
    internal const double Step = 20;

    public static readonly BindableProperty GuidesProperty = BindableProperty.Create(nameof(Guides), typeof(string), typeof(TreeLines), "", propertyChanged: (b, _, v) => ((TreeLines)b).SetWidth((string?)v));
    public static readonly BindableProperty OpenProperty = BindableProperty.Create(nameof(Open), typeof(bool?), typeof(TreeLines));
    public static readonly BindableProperty ColorProperty = BindableProperty.Create(nameof(Color), typeof(Color), typeof(TreeLines));

    /// <summary>One character for each level, see <see cref="TreeRow"/>.</summary>
    public string Guides { get => (string)GetValue(GuidesProperty); set => SetValue(GuidesProperty, value); }
    /// <summary>Null: no arrow.</summary>
    public bool? Open { get => (bool?)GetValue(OpenProperty); set => SetValue(OpenProperty, value); }
    public Color? Color { get => (Color?)GetValue(ColorProperty); set => SetValue(ColorProperty, value); }

    public event EventHandler? Toggled;
    internal void Toggle() => Toggled?.Invoke(this, EventArgs.Empty);

    public TreeLines()
    {
        SetDynamicResource(ColorProperty, "LineStrong");
        SetWidth("");
    }

    // The arrow has the last step. It stays empty when there is no arrow.
    void SetWidth(string? guides) => WidthRequest = ((guides?.Length ?? 0) + 1) * Step;
}

/// <summary>One path for all lines of a row, and one button.</summary>
sealed class TreeLinesHandler() : ViewHandler<TreeLines, WC.Grid>(Map)
{
    static readonly PropertyMapper<TreeLines, TreeLinesHandler> Map = new(ViewMapper)
    {
        [nameof(TreeLines.Guides)] = (h, _) => h.DrawLines(),
        [nameof(TreeLines.Open)] = (h, v) => h.SetOpen(v.Open),
        [nameof(TreeLines.Color)] = (h, v) => h._lines.Stroke = Draw.Brush(v.Color)
    };
    readonly Microsoft.UI.Xaml.Shapes.Path _lines = Draw.NewPath(16, 1.25), _arrow = Draw.NewPath(14, 1.8);
    WC.Button? _button;

    protected override WC.Grid CreatePlatformView()
    {
        _button = new()
        {
            // Not a stop for the Tab key: the row is one, and the arrow keys open and close it.
            IsTabStop = false, Padding = new(0), MinWidth = 0, MinHeight = 0, Width = TreeLines.Step, Height = 24, CornerRadius = new(4),
            HorizontalAlignment = W.HorizontalAlignment.Right, VerticalAlignment = W.VerticalAlignment.Center,
            Content = new WC.Canvas { Width = 14, Height = 14, Children = { _arrow } }
        };
        _button.Background = _button.BorderBrush = new W.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent);
        _arrow.Opacity = 0.75;
        _arrow.SetBinding(W.Shapes.Shape.StrokeProperty, new W.Data.Binding { Source = _button, Path = new(nameof(_button.Foreground)) });
        return new() { Children = { _lines, _button } };
    }

    protected override void ConnectHandler(WC.Grid g) { base.ConnectHandler(g); g.SizeChanged += OnSize; _button!.Click += OnClick; }
    protected override void DisconnectHandler(WC.Grid g) { g.SizeChanged -= OnSize; _button!.Click -= OnClick; base.DisconnectHandler(g); }
    void OnClick(object sender, W.RoutedEventArgs e) => VirtualView?.Toggle();
    void OnSize(object sender, W.SizeChangedEventArgs e) { if (e.NewSize.Height != e.PreviousSize.Height) DrawLines(); }

    void DrawLines()
    {
        double height = PlatformView.ActualHeight;
        var d = new StringBuilder();
        for (int i = 0; i < VirtualView.Guides.Length; i++)
        {
            char c = VirtualView.Guides[i];
            double x = (i + 0.5) * TreeLines.Step, middle = height / 2;
            if (c is '│' or '├') d.Append(CultureInfo.InvariantCulture, $"M{x} 0V{height}");
            if (c is '└') d.Append(CultureInfo.InvariantCulture, $"M{x} 0V{middle}");
            if (c is '├' or '└') d.Append(CultureInfo.InvariantCulture, $"M{x} {middle}h9");
        }
        Draw.SetData(_lines, height > 0 && d.Length > 0 ? d.ToString() : null);
    }

    void SetOpen(bool? open)
    {
        _button!.Visibility = open is null ? W.Visibility.Collapsed : W.Visibility.Visible;
        if (open is null) return;
        Draw.SetPicture(_arrow, open.Value ? "down" : "chevron");
        W.Automation.AutomationProperties.SetName(_button, open.Value ? "Close" : "Open");
    }
}
