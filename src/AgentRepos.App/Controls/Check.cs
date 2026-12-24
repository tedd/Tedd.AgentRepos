using Microsoft.Maui.Handlers;
using W = Microsoft.UI.Xaml;
using WC = Microsoft.UI.Xaml.Controls;

namespace AgentRepos.App.Controls;

/// <summary>
/// The check box of Windows with its text, so a click on the text works too. The CheckBox of MAUI has no text, and it reports a change by the program like a change by the user.
/// </summary>
public sealed class Check : View
{
    public static readonly BindableProperty TextProperty = BindableProperty.Create(nameof(Text), typeof(string), typeof(Check));
    public static readonly BindableProperty IsCheckedProperty = BindableProperty.Create(nameof(IsChecked), typeof(bool?), typeof(Check), false);
    public static readonly BindableProperty StrongProperty = BindableProperty.Create(nameof(Strong), typeof(bool), typeof(Check), false);

    public string? Text { get => (string?)GetValue(TextProperty); set => SetValue(TextProperty, value); }
    /// <summary>Null: some of the things for which the box stands are on. A click then switches all on.</summary>
    public bool? IsChecked { get => (bool?)GetValue(IsCheckedProperty); set => SetValue(IsCheckedProperty, value); }
    public bool Strong { get => (bool)GetValue(StrongProperty); set => SetValue(StrongProperty, value); }

    /// <summary>The user switched it on or off. Not raised when the program sets <see cref="IsChecked"/>.</summary>
    public event EventHandler<bool>? Toggled;
    internal void Toggle(bool on)
    {
        // In this way a binding stays and can change the value again.
        SetValueFromRenderer(IsCheckedProperty, on);
        Toggled?.Invoke(this, on);
    }
}

sealed class CheckHandler() : ViewHandler<Check, WC.CheckBox>(Map)
{
    static readonly PropertyMapper<Check, CheckHandler> Map = new(ViewMapper)
    {
        [nameof(Check.Text)] = (h, v) =>
        {
            bool none = string.IsNullOrEmpty(v.Text);
            h._text.Text = v.Text ?? "";
            h.PlatformView.Content = none ? null : h._text;
            // Without a text of its own the box stands for all of its place, for example for the row of a list.
            h.PlatformView.HorizontalAlignment = none ? W.HorizontalAlignment.Stretch : W.HorizontalAlignment.Left;
        },
        [nameof(Check.IsChecked)] = (h, v) => h.PlatformView.IsChecked = v.IsChecked,
        [nameof(Check.Strong)] = (h, v) => h._text.FontWeight = v.Strong ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal
    };
    readonly WC.TextBlock _text = new() { FontSize = 13, TextWrapping = W.TextWrapping.Wrap };

    // A list of MAUI makes the corners of the controls in it square, so the radius is set here.
    protected override WC.CheckBox CreatePlatformView() => new() { MinWidth = 0, Padding = new(8, 6, 0, 0), CornerRadius = new(4) };
    protected override void ConnectHandler(WC.CheckBox b) { base.ConnectHandler(b); b.Click += OnClick; }
    protected override void DisconnectHandler(WC.CheckBox b) { b.Click -= OnClick; base.DisconnectHandler(b); }
    void OnClick(object sender, W.RoutedEventArgs e)
    {
        bool on = VirtualView.IsChecked is not true;
        PlatformView.IsChecked = on;
        VirtualView.Toggle(on);
    }
}
