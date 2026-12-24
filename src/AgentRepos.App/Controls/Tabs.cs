using Microsoft.Maui.Handlers;
using WC = Microsoft.UI.Xaml.Controls;

namespace AgentRepos.App.Controls;

public sealed record TabItem(string Key, string Text);

/// <summary>Some words in a row, one of them is selected: parts of a page, or a filter. The SelectorBar of Windows.</summary>
public sealed class Tabs : View
{
    public static readonly BindableProperty ItemsProperty = BindableProperty.Create(nameof(Items), typeof(IReadOnlyList<TabItem>), typeof(Tabs), Array.Empty<TabItem>());
    public static readonly BindableProperty SelectedProperty = BindableProperty.Create(nameof(Selected), typeof(string), typeof(Tabs), "");

    /// <summary>A new list with the same keys changes only the texts.</summary>
    public IReadOnlyList<TabItem> Items { get => (IReadOnlyList<TabItem>)GetValue(ItemsProperty); set => SetValue(ItemsProperty, value); }
    /// <summary>The key of the selected item.</summary>
    public string Selected { get => (string)GetValue(SelectedProperty); set => SetValue(SelectedProperty, value); }

    /// <summary>The user selected another item. Not raised when the program sets <see cref="Selected"/>.</summary>
    public event Action<string>? Picked;
    internal void Pick(string key) { Selected = key; Picked?.Invoke(key); }
}

sealed class TabsHandler() : ViewHandler<Tabs, WC.SelectorBar>(Map)
{
    static readonly PropertyMapper<Tabs, TabsHandler> Map = new(ViewMapper)
    {
        [nameof(Tabs.Items)] = (h, v) => h.SetItems(v),
        [nameof(Tabs.Selected)] = (h, v) => h.SetItems(v)
    };
    bool _own;

    protected override WC.SelectorBar CreatePlatformView() => new() { Padding = new(0) };
    protected override void ConnectHandler(WC.SelectorBar b) { base.ConnectHandler(b); b.SelectionChanged += OnSelection; }
    protected override void DisconnectHandler(WC.SelectorBar b) { b.SelectionChanged -= OnSelection; base.DisconnectHandler(b); }
    void OnSelection(WC.SelectorBar b, WC.SelectorBarSelectionChangedEventArgs e) { if (!_own && b.SelectedItem?.Tag is string k && k != VirtualView.Selected) VirtualView.Pick(k); }

    void SetItems(Tabs v)
    {
        _own = true;
        var bar = PlatformView;
        if (!bar.Items.Select(i => (string)i.Tag).SequenceEqual(v.Items.Select(i => i.Key)))
        {
            // An item that stays keeps the focus.
            foreach (var old in bar.Items.Where(o => v.Items.All(i => i.Key != (string)o.Tag)).ToList()) bar.Items.Remove(old);
            for (int i = 0; i < v.Items.Count; i++) if (i >= bar.Items.Count || (string)bar.Items[i].Tag != v.Items[i].Key) bar.Items.Insert(i, new() { Tag = v.Items[i].Key, FontSize = 13 });
            while (bar.Items.Count > v.Items.Count) bar.Items.RemoveAt(bar.Items.Count - 1);
        }
        for (int i = 0; i < v.Items.Count; i++) if (bar.Items[i].Text != v.Items[i].Text) bar.Items[i].Text = v.Items[i].Text;
        var now = bar.Items.FirstOrDefault(i => (string)i.Tag == v.Selected);
        if (bar.SelectedItem != now) bar.SelectedItem = now;
        _own = false;
    }
}
