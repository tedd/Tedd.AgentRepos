using Microsoft.Maui.Handlers;
using W = Microsoft.UI.Xaml;
using WC = Microsoft.UI.Xaml.Controls;

namespace AgentRepos.App.Controls;

/// <summary>Quiet: no field until the mouse is on it. Link: the same with little space and the accent colour, to stand in a text. Card: a field for other content, which lies above it with InputTransparent.</summary>
public enum ButtonKind { Normal, Primary, Quiet, Link, Card }

/// <summary>A button of Windows with a picture, a text, or both. Its name for a screen reader is the description, the text or the first line of the tooltip.</summary>
public sealed class IconButton : View
{
    public static readonly BindableProperty TextProperty = BindableProperty.Create(nameof(Text), typeof(string), typeof(IconButton));
    public static readonly BindableProperty IconProperty = BindableProperty.Create(nameof(Icon), typeof(string), typeof(IconButton));
    public static readonly BindableProperty KindProperty = BindableProperty.Create(nameof(Kind), typeof(ButtonKind), typeof(IconButton), ButtonKind.Normal,
        propertyChanged: (b, _, v) => { if (v is ButtonKind.Link) ((IconButton)b).SetDynamicResource(ColorProperty, "Accent"); });
    public static readonly BindableProperty ColorProperty = BindableProperty.Create(nameof(Color), typeof(Color), typeof(IconButton));
    public static readonly BindableProperty FillProperty = BindableProperty.Create(nameof(Fill), typeof(Color), typeof(IconButton));
    public static readonly BindableProperty EdgeProperty = BindableProperty.Create(nameof(Edge), typeof(Color), typeof(IconButton));

    public string? Text { get => (string?)GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public string? Icon { get => (string?)GetValue(IconProperty); set => SetValue(IconProperty, value); }
    /// <summary>Set it once, in XAML.</summary>
    public ButtonKind Kind { get => (ButtonKind)GetValue(KindProperty); set => SetValue(KindProperty, value); }
    /// <summary>For the text and the picture. Null: the colour of Windows.</summary>
    public Color? Color { get => (Color?)GetValue(ColorProperty); set => SetValue(ColorProperty, value); }
    // Only for the kind Card. They are properties because the colours change with the theme.
    public Color? Fill { get => (Color?)GetValue(FillProperty); set => SetValue(FillProperty, value); }
    public Color? Edge { get => (Color?)GetValue(EdgeProperty); set => SetValue(EdgeProperty, value); }

    public event EventHandler? Clicked;
    internal void Click() => Clicked?.Invoke(this, EventArgs.Empty);

    public IconButton()
    {
        SetDynamicResource(FillProperty, "Surface");
        SetDynamicResource(EdgeProperty, "Line");
    }
}

sealed class IconButtonHandler() : ViewHandler<IconButton, WC.Button>(Map)
{
    static readonly PropertyMapper<IconButton, IconButtonHandler> Map = new(ViewMapper)
    {
        [nameof(IconButton.Kind)] = (h, v) => h.SetKind(v),
        [nameof(IconButton.Fill)] = (h, v) => { if (v.Kind == ButtonKind.Card) h.PlatformView.Background = Draw.Brush(v.Fill); },
        [nameof(IconButton.Edge)] = (h, v) => { if (v.Kind == ButtonKind.Card) h.PlatformView.BorderBrush = Draw.Brush(v.Edge); },
        [nameof(IconButton.Text)] = (h, v) => h.SetContent(v),
        [nameof(IconButton.Icon)] = (h, v) => h.SetContent(v),
        [nameof(IconButton.Color)] = (h, v) => h.SetColor(v.Color),
        [nameof(IconButton.IsEnabled)] = (h, v) => { ViewMapper.UpdateProperty(h, v, nameof(IconButton.IsEnabled)); h._path.Opacity = v.IsEnabled ? 1 : 0.4; },
        ["ToolTip"] = (h, v) => { ViewMapper.UpdateProperty(h, v, "ToolTip"); h.SetName(v); }
    };
    readonly Microsoft.UI.Xaml.Shapes.Path _path = Draw.NewPath(16, 1.5);
    WC.Grid? _picture;
    readonly WC.TextBlock _text = new() { FontSize = 13, VerticalAlignment = W.VerticalAlignment.Center, TextTrimming = W.TextTrimming.CharacterEllipsis };

    protected override WC.Button CreatePlatformView()
    {
        _picture = new() { Width = 16, Height = 16, VerticalAlignment = W.VerticalAlignment.Center, Children = { _path } };
        // A grid and not a stack, so that a long text ends with "…" in a narrow button.
        var content = new WC.Grid { ColumnDefinitions = { new() { Width = W.GridLength.Auto }, new() }, Children = { _picture, _text } };
        WC.Grid.SetColumn(_text, 1);
        var b = new WC.Button { MinWidth = 0, MinHeight = 0, CornerRadius = new(6), Content = content };
        _path.SetBinding(W.Shapes.Shape.StrokeProperty, new W.Data.Binding { Source = b, Path = new(nameof(b.Foreground)) });
        return b;
    }

    protected override void ConnectHandler(WC.Button b) { base.ConnectHandler(b); b.Click += OnClick; }
    protected override void DisconnectHandler(WC.Button b) { b.Click -= OnClick; base.DisconnectHandler(b); }
    void OnClick(object sender, W.RoutedEventArgs e) => VirtualView?.Click();

    void SetKind(IconButton v)
    {
        var b = PlatformView;
        if (v.Kind == ButtonKind.Primary) b.Style = (W.Style)W.Application.Current.Resources["AccentButtonStyle"];
        if (v.Kind is ButtonKind.Quiet or ButtonKind.Link) b.Resources["ButtonBackgroundDisabled"] = b.Resources["ButtonBorderBrushDisabled"] = b.Background = b.BorderBrush = new W.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent);
        if (v.Kind == ButtonKind.Card) { b.CornerRadius = new(8); b.HorizontalAlignment = W.HorizontalAlignment.Stretch; b.VerticalAlignment = W.VerticalAlignment.Stretch; }
    }

    void SetContent(IconButton v)
    {
        bool text = !string.IsNullOrEmpty(v.Text), icon = !string.IsNullOrEmpty(v.Icon);
        _text.Text = v.Text ?? "";
        _text.Visibility = text ? W.Visibility.Visible : W.Visibility.Collapsed;
        Draw.SetPicture(_path, v.Icon);
        _picture!.Visibility = icon ? W.Visibility.Visible : W.Visibility.Collapsed;
        _text.Margin = new(icon ? 6 : 0, 0, 0, 0);
        PlatformView.Padding = v.Kind == ButtonKind.Card ? new(0) : v.Kind == ButtonKind.Link ? new(4, 1, 4, 2) : text ? new(icon ? 9 : 11, 4, 11, 5) : new(6);
        SetName(v);
    }

    void SetName(IconButton v)
    {
        if (!string.IsNullOrEmpty(SemanticProperties.GetDescription(v))) return;
        // Windows finds the name only in a content that is one text, and here the content is a picture and a text.
        W.Automation.AutomationProperties.SetName(PlatformView, !string.IsNullOrEmpty(v.Text) ? v.Text : (ToolTipProperties.GetText(v) as string ?? "").Split('\n')[0]);
    }

    void SetColor(Color? c)
    {
        if (Draw.Brush(c) is not { } brush) return;
        PlatformView.Foreground = brush;
        foreach (var state in new[] { "ButtonForegroundPointerOver", "ButtonForegroundPressed" }) PlatformView.Resources[state] = brush;
    }
}
