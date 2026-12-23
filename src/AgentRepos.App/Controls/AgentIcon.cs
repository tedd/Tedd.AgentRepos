using Microsoft.Maui.Handlers;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Path = Microsoft.UI.Xaml.Shapes.Path;
using W = Microsoft.UI.Xaml;
using WC = Microsoft.UI.Xaml.Controls;

namespace AgentRepos.App.Controls;

/// <summary>Solid: the agent is certain or probable. Dashed: possible, or nobody is known. The tooltip has the words.</summary>
public sealed class AgentIcon : View
{
    public static readonly BindableProperty AgentProperty = BindableProperty.Create(nameof(Agent), typeof(string), typeof(AgentIcon), null, propertyChanged: (b, _, _) => ((AgentIcon)b).Paint());
    public static readonly BindableProperty LevelProperty = BindableProperty.Create(nameof(Level), typeof(ClaimLevel), typeof(AgentIcon), ClaimLevel.Certain, propertyChanged: (b, _, _) => ((AgentIcon)b).Paint());
    public static readonly BindableProperty SizeProperty = BindableProperty.Create(nameof(Size), typeof(double), typeof(AgentIcon), 20d);
    public static readonly BindableProperty FillProperty = BindableProperty.Create(nameof(Fill), typeof(Color), typeof(AgentIcon));
    public static readonly BindableProperty EdgeProperty = BindableProperty.Create(nameof(Edge), typeof(Color), typeof(AgentIcon));
    public static readonly BindableProperty InkProperty = BindableProperty.Create(nameof(Ink), typeof(Color), typeof(AgentIcon));

    /// <summary>Null when nobody is known.</summary>
    public string? Agent { get => (string?)GetValue(AgentProperty); set => SetValue(AgentProperty, value); }
    public ClaimLevel Level { get => (ClaimLevel)GetValue(LevelProperty); set => SetValue(LevelProperty, value); }
    public double Size { get => (double)GetValue(SizeProperty); set => SetValue(SizeProperty, value); }
    // Set by Paint. They are properties because the colours change with the theme.
    public Color? Fill { get => (Color?)GetValue(FillProperty); set => SetValue(FillProperty, value); }
    public Color? Edge { get => (Color?)GetValue(EdgeProperty); set => SetValue(EdgeProperty, value); }
    public Color? Ink { get => (Color?)GetValue(InkProperty); set => SetValue(InkProperty, value); }

    public AgentIcon()
    {
        VerticalOptions = LayoutOptions.Center;
        Paint();
    }

    void Paint()
    {
        bool solid = Agent is not null && Level != ClaimLevel.Possible;
        SetDynamicResource(FillProperty, solid ? Palette.OfAgent(Agent!) : "None");
        SetDynamicResource(EdgeProperty, solid ? "None" : "LineStrong");
        SetDynamicResource(InkProperty, solid ? Agent == AgentIds.Cursor ? "GlyphOfCursor" : "Glyph" : Agent is null ? "Ink3" : "Ink2");
    }
}

sealed class AgentIconHandler() : ViewHandler<AgentIcon, WC.Grid>(Map)
{
    static readonly PropertyMapper<AgentIcon, AgentIconHandler> Map = new(ViewMapper)
    {
        [nameof(AgentIcon.Size)] = (h, v) => h.Resize(v.Size),
        [nameof(AgentIcon.Agent)] = (h, v) => h.SetAgent(v.Agent),
        [nameof(AgentIcon.Fill)] = (h, v) => h._box.Fill = Draw.Brush(v.Fill),
        [nameof(AgentIcon.Edge)] = (h, v) => h._box.Stroke = Draw.Brush(v.Edge),
        [nameof(AgentIcon.Ink)] = (h, v) => h._path.Stroke = h._text.Foreground = Draw.Brush(v.Ink)
    };
    readonly Rectangle _box = new() { StrokeThickness = 1.5, StrokeDashArray = [2, 1.6] };
    readonly Path _path = Draw.NewPath(14, 1.8);
    readonly WC.TextBlock _text = new() { HorizontalAlignment = W.HorizontalAlignment.Center, VerticalAlignment = W.VerticalAlignment.Center, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };

    protected override WC.Grid CreatePlatformView() => new() { Children = { _box, _path, _text } };

    void Resize(double size)
    {
        PlatformView.Width = PlatformView.Height = size;
        _box.RadiusX = _box.RadiusY = size / 4;
        _text.FontSize = size / 2;
        // The picture has 70 % of the field.
        Draw.SetSize(_path, size * 0.7);
        _path.Margin = new(size * 0.15, size * 0.15, 0, 0);
    }

    void SetAgent(string? agent)
    {
        var picture = agent is null ? null : Icons.Agents.GetValueOrDefault(agent);
        Draw.SetData(_path, picture);
        _text.Text = picture is not null ? "" : agent is null ? "?" : AgentIds.DisplayName(agent)[..1];
    }
}
