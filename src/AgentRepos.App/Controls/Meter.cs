using Microsoft.Maui.Handlers;
using W = Microsoft.UI.Xaml;
using WC = Microsoft.UI.Xaml.Controls;

namespace AgentRepos.App.Controls;

/// <summary>How much is left, 0 to 100. The ProgressBar of Windows with a thick line; the one of MAUI has a track of one pixel.</summary>
public sealed class Meter : View
{
    internal const double Thick = 6;
    public static readonly BindableProperty ValueProperty = BindableProperty.Create(nameof(Value), typeof(double), typeof(Meter), 0d);
    public static readonly BindableProperty LowProperty = BindableProperty.Create(nameof(Low), typeof(bool), typeof(Meter), false, propertyChanged: (b, _, _) => ((Meter)b).Paint());
    public static readonly BindableProperty FillProperty = BindableProperty.Create(nameof(Fill), typeof(Color), typeof(Meter));
    public static readonly BindableProperty TrackProperty = BindableProperty.Create(nameof(Track), typeof(Color), typeof(Meter));

    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    /// <summary>Little is left: another colour.</summary>
    public bool Low { get => (bool)GetValue(LowProperty); set => SetValue(LowProperty, value); }
    // Set by Paint. They are properties because the colours change with the theme.
    public Color? Fill { get => (Color?)GetValue(FillProperty); set => SetValue(FillProperty, value); }
    public Color? Track { get => (Color?)GetValue(TrackProperty); set => SetValue(TrackProperty, value); }

    public Meter()
    {
        HeightRequest = Thick;
        SetDynamicResource(TrackProperty, "MeterTrack");
        Paint();
    }

    void Paint() => SetDynamicResource(FillProperty, Low ? "MeterLow" : "Meter");
}

sealed class MeterHandler() : ViewHandler<Meter, WC.ProgressBar>(Map)
{
    static readonly PropertyMapper<Meter, MeterHandler> Map = new(ViewMapper)
    {
        [nameof(Meter.Value)] = (h, v) => h.PlatformView.Value = v.Value,
        [nameof(Meter.Fill)] = (h, v) => h.PlatformView.Foreground = Draw.Brush(v.Fill),
        [nameof(Meter.Track)] = (h, v) => h.PlatformView.Background = Draw.Brush(v.Track)
    };

    protected override WC.ProgressBar CreatePlatformView()
    {
        var round = new W.CornerRadius(Meter.Thick / 2);
        return new() { Maximum = 100, CornerRadius = round, Resources = { ["ProgressBarTrackHeight"] = Meter.Thick, ["ProgressBarTrackCornerRadius"] = round } };
    }
}
