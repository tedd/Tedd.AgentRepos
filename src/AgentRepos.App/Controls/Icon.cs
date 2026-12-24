using Microsoft.Maui.Handlers;
using Microsoft.Maui.Platform;
using Microsoft.UI.Xaml.Media;
using SolidColorBrush = Microsoft.UI.Xaml.Media.SolidColorBrush;
using W = Microsoft.UI.Xaml;
using WC = Microsoft.UI.Xaml.Controls;
using WPath = Microsoft.UI.Xaml.Shapes.Path;

namespace AgentRepos.App.Controls;

/// <summary>A picture of <see cref="Icons"/>.</summary>
public sealed class Icon : View
{
    public static readonly BindableProperty NameProperty = BindableProperty.Create(nameof(Name), typeof(string), typeof(Icon), "");
    public static readonly BindableProperty ColorProperty = BindableProperty.Create(nameof(Color), typeof(Color), typeof(Icon), Colors.Gray);
    public static readonly BindableProperty SizeProperty = BindableProperty.Create(nameof(Size), typeof(double), typeof(Icon), 16d);

    public string? Name { get => (string?)GetValue(NameProperty); set => SetValue(NameProperty, value); }
    public Color Color { get => (Color)GetValue(ColorProperty); set => SetValue(ColorProperty, value); }
    public double Size { get => (double)GetValue(SizeProperty); set => SetValue(SizeProperty, value); }

    public Icon()
    {
        SetDynamicResource(ColorProperty, "Ink2");
        VerticalOptions = LayoutOptions.Center;
    }
}

/// <summary>The Path of MAUI makes a drawing surface for each picture, and a list has hundreds of them. So this is a path of WinUI.</summary>
sealed class IconHandler() : ViewHandler<Icon, WC.Canvas>(Map)
{
    static readonly PropertyMapper<Icon, IconHandler> Map = new(ViewMapper)
    {
        [nameof(Icon.Name)] = (h, v) => Draw.SetPicture(h._path, v.Name),
        [nameof(Icon.Color)] = (h, v) => h._path.Stroke = Draw.Brush(v.Color),
        [nameof(Icon.Size)] = (h, v) => { h.PlatformView.Width = h.PlatformView.Height = v.Size; Draw.SetSize(h._path, v.Size); }
    };
    readonly WPath _path = Draw.NewPath(16);

    // A grid would cut a picture that is smaller than 16. With a background the whole field answers to the mouse, for the tooltip. The lines alone are thin.
    protected override WC.Canvas CreatePlatformView() => new() { Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), Children = { _path } };
}

/// <summary>Parts that the own controls share.</summary>
static class Draw
{
    /// <summary>A path on a field of 16. For another size put it into a Canvas: the layout does not know the scale, and a Grid that is smaller than 16 cuts the path.</summary>
    public static WPath NewPath(double size, double stroke = 1.6)
    {
        var p = new WPath
        {
            StrokeThickness = stroke, StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
            HorizontalAlignment = W.HorizontalAlignment.Left, VerticalAlignment = W.VerticalAlignment.Top, RenderTransform = new ScaleTransform()
        };
        SetSize(p, size);
        return p;
    }

    public static void SetSize(WPath p, double size) => ((ScaleTransform)p.RenderTransform).ScaleX = ((ScaleTransform)p.RenderTransform).ScaleY = size / 16;

    public static void SetPicture(WPath p, string? name) => SetData(p, name is null ? null : Icons.Paths.GetValueOrDefault(name));

    public static void SetData(WPath p, string? data)
    {
        p.Data = data is null ? null : (Geometry)W.Markup.XamlBindingHelper.ConvertValue(typeof(Geometry), data);
        p.Visibility = data is null ? W.Visibility.Collapsed : W.Visibility.Visible;
    }

    public static SolidColorBrush? Brush(Color? c) => c is null ? null : new(c.ToWindowsColor());
}
