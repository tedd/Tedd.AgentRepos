using Microsoft.Maui.Handlers;
using W = Microsoft.UI.Xaml;
using WC = Microsoft.UI.Xaml.Controls;

namespace AgentRepos.App.Controls;

/// <summary>A short state: a picture and some words on a coloured field.</summary>
public sealed class Badge : View
{
    public static readonly BindableProperty TextProperty = BindableProperty.Create(nameof(Text), typeof(string), typeof(Badge));
    public static readonly BindableProperty IconProperty = BindableProperty.Create(nameof(Icon), typeof(string), typeof(Badge));
    public static readonly BindableProperty KindProperty = BindableProperty.Create(nameof(Kind), typeof(BadgeKind), typeof(Badge), BadgeKind.Info, propertyChanged: (b, _, _) => ((Badge)b).Paint());
    public static readonly BindableProperty FillProperty = BindableProperty.Create(nameof(Fill), typeof(Color), typeof(Badge));
    public static readonly BindableProperty InkProperty = BindableProperty.Create(nameof(Ink), typeof(Color), typeof(Badge));

    public string? Text { get => (string?)GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public string? Icon { get => (string?)GetValue(IconProperty); set => SetValue(IconProperty, value); }
    public BadgeKind Kind { get => (BadgeKind)GetValue(KindProperty); set => SetValue(KindProperty, value); }
    // Set by Paint. They are properties because the colours change with the theme.
    public Color? Fill { get => (Color?)GetValue(FillProperty); set => SetValue(FillProperty, value); }
    public Color? Ink { get => (Color?)GetValue(InkProperty); set => SetValue(InkProperty, value); }

    public Badge()
    {
        HorizontalOptions = LayoutOptions.Start;
        VerticalOptions = LayoutOptions.Center;
        Paint();
    }

    void Paint()
    {
        SetDynamicResource(FillProperty, Kind switch { BadgeKind.Critical => "CriticalBg", BadgeKind.Warning => "WarningBg", BadgeKind.Good => "GoodBg", BadgeKind.Plain or BadgeKind.Strong => "None", _ => "InfoBg" });
        SetDynamicResource(InkProperty, Kind switch { BadgeKind.Critical => "Critical", BadgeKind.Warning => "Warning", BadgeKind.Good => "Good", BadgeKind.Strong => "Ink", _ => "Ink2" });
    }
}

/// <summary>One control of WinUI for each badge. A border, a stack, a picture and a label of MAUI would be four in each row of a list.</summary>
sealed class BadgeHandler : ViewHandler<Badge, WC.Border>
{
    static readonly PropertyMapper<Badge, BadgeHandler> Map = new(ViewMapper)
    {
        [nameof(Badge.Text)] = (h, v) =>
        {
            bool none = string.IsNullOrEmpty(v.Text);
            h._text.Text = v.Text ?? "";
            h._text.Visibility = none ? W.Visibility.Collapsed : W.Visibility.Visible;
            h._picture.Margin = new(0, 0, none ? 0 : 4, 0);
        },
        [nameof(Badge.Icon)] = (h, v) => { Draw.SetPicture(h._path, v.Icon); h._picture.Visibility = h._path.Visibility; },
        [nameof(Badge.Kind)] = (h, v) => h.PlatformView.Padding = v.Kind is BadgeKind.Plain or BadgeKind.Strong ? new(0) : new(6, 1, 7, 2),
        [nameof(Badge.Fill)] = (h, v) => h.PlatformView.Background = Draw.Brush(v.Fill),
        [nameof(Badge.Ink)] = (h, v) => h._path.Stroke = h._text.Foreground = Draw.Brush(v.Ink)
    };
    readonly Microsoft.UI.Xaml.Shapes.Path _path = Draw.NewPath(13);
    readonly WC.Canvas _picture; // a grid cuts a picture that is made smaller
    readonly WC.TextBlock _text = new() { FontSize = 12, VerticalAlignment = W.VerticalAlignment.Center, TextTrimming = W.TextTrimming.CharacterEllipsis };

    public BadgeHandler() : base(Map) => _picture = new() { Width = 13, Height = 13, VerticalAlignment = W.VerticalAlignment.Center, Children = { _path } };

    /// <summary>A grid and not a stack: a stack gives the text all the width that it wants, and then a long text has no dots at its end.</summary>
    protected override WC.Border CreatePlatformView()
    {
        WC.Grid.SetColumn(_text, 1);
        return new() { CornerRadius = new(5), Child = new WC.Grid { ColumnDefinitions = { new() { Width = W.GridLength.Auto }, new() }, Children = { _picture, _text } } };
    }
}
