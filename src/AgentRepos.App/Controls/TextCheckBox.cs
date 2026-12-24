using Microsoft.Maui.Handlers;

namespace AgentRepos.App.Controls;

/// <summary>A check box with words. The check box of MAUI has none, and words beside it would not answer to a click.</summary>
public sealed class TextCheckBox : CheckBox
{
    public static readonly BindableProperty TextProperty = BindableProperty.Create(nameof(Text), typeof(string), typeof(TextCheckBox), "");
    public static readonly BindableProperty InkProperty = BindableProperty.Create(nameof(Ink), typeof(Color), typeof(TextCheckBox));

    public string Text { get => (string)GetValue(TextProperty); set => SetValue(TextProperty, value); }
    // A property because the colour changes with the theme.
    public Color? Ink { get => (Color?)GetValue(InkProperty); set => SetValue(InkProperty, value); }

    public TextCheckBox() => SetDynamicResource(InkProperty, "Ink");

    internal static void Setup()
    {
        CheckBoxHandler.Mapper.AppendToMapping(nameof(Text), Show);
        CheckBoxHandler.Mapper.AppendToMapping(nameof(Ink), Show);
    }

    static void Show(ICheckBoxHandler h, ICheckBox v)
    {
        if (v is not TextCheckBox c) return;
        if (h.PlatformView.Content is not Microsoft.UI.Xaml.Controls.TextBlock t) h.PlatformView.Content = t = new() { FontSize = 13, Margin = new(8, 0, 0, 0) };
        t.Text = c.Text;
        t.Foreground = Draw.Brush(c.Ink);
        // The text block gives no name to the box.
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(h.PlatformView, c.Text);
    }
}
