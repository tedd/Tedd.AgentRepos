using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.Maui.Controls.Handlers.Items2;
using W = Microsoft.UI.Xaml;
using WC = Microsoft.UI.Xaml.Controls;

namespace AgentRepos.App.Controls;

/// <summary>
/// A list of <see cref="Line"/>. A click or Enter on a line raises <see cref="LineClicked"/>.
/// The template of a line is the resource with the name of its class, for example x:Key="RepoLine", in the page or in App.xaml.
/// </summary>
public sealed class RowsView : CollectionView
{
    public event Action<Line>? LineClicked;
    /// <summary>The right (true) or left arrow key on a line. In a tree these keys open and close.</summary>
    public event Action<Line, bool>? LineOpened;

    public RowsView()
    {
        SelectionMode = SelectionMode.None;
        // The default scrolls to the first row with each new or removed row.
        ItemsUpdatingScrollMode = ItemsUpdatingScrollMode.KeepScrollOffset;
        ItemTemplate = new ByClassName(this);
    }

    /// <summary>Not with ScrollTo of MAUI: directly after a change of the rows it can loop without end in ItemsView.StartBringItemIntoView.</summary>
    public void ScrollToTop() => Find<WC.ScrollViewer>(Handler?.PlatformView as WC.ItemsView)?.ChangeView(null, 0, null, disableAnimation: true);

    sealed class ByClassName(RowsView list) : DataTemplateSelector
    {
        readonly Dictionary<Type, DataTemplate> _found = [];

        protected override DataTemplate OnSelectTemplate(object item, BindableObject container)
        {
            var type = item.GetType();
            if (_found.TryGetValue(type, out var known)) return known;
            for (Element? e = list; e is not null; e = e.Parent)
                if (e is VisualElement v && v.Resources.TryGetValue(type.Name, out var t)) return _found[type] = (DataTemplate)t;
            return _found[type] = (DataTemplate)Application.Current!.Resources[type.Name];
        }
    }

    /// <summary>MAUI has only a selection. The control below it has a click, which the keyboard and a screen reader can do too.</summary>
    internal static void Setup() => CollectionViewHandler2.Mapper.AppendToMapping(nameof(LineClicked), (h, v) =>
    {
        if (v is not RowsView list || h.PlatformView is not WC.ItemsView w || w.IsItemInvokedEnabled) return;
        w.IsItemInvokedEnabled = true;
        w.ItemInvoked += (_, e) => { if (LineOf(e.InvokedItem) is { } l) list.LineClicked?.Invoke(l); };
        w.KeyDown += (_, e) =>
        {
            if (e.Key is Windows.System.VirtualKey.Left or Windows.System.VirtualKey.Right && LineAt(w, w.CurrentItemIndex) is { } l) list.LineOpened?.Invoke(l, e.Key == Windows.System.VirtualKey.Right);
        };
        w.Loaded += (_, _) =>
        {
            // Loaded comes again when the list was out of the window. The entry for the panel itself says that it has the events.
            if (Find<WC.ItemsRepeater>(w) is not { } rows || Names.TryGetValue(rows, out _)) return;
            Names.Add(rows, new(rows));
            for (int i = 0; i < rows.ItemsSourceView?.Count; i++) if (rows.TryGetElement(i) is { } row) Names.GetValue(row, x => new(x)).Follow(LineAt(w, i));
            rows.ElementPrepared += (_, e) => Names.GetValue(e.Element, x => new(x)).Follow(LineAt(w, e.Index));
            rows.ElementClearing += (_, e) => { if (Names.TryGetValue(e.Element, out var n)) n.Follow(null); };
        };
    });

    /// <summary>MAUI gives a row its name for a screen reader only when the row appears. But a line can change, for example from "closed" to "open".</summary>
    sealed class RowName(W.UIElement row)
    {
        Line? _line;
        public void Follow(Line? line)
        {
            if (_line is not null) _line.PropertyChanged -= Set;
            _line = line;
            if (line is null) return;
            line.PropertyChanged += Set;
            Set(line, null);
        }
        void Set(object? line, PropertyChangedEventArgs? _) => W.Automation.AutomationProperties.SetName(row, line!.ToString());
    }
    static readonly ConditionalWeakTable<W.UIElement, RowName> Names = [];

    /// <summary>The parts of the control. It does not give them, because MAUI has another template for it.</summary>
    static T? Find<T>(W.DependencyObject? from) where T : W.DependencyObject
    {
        for (int i = 0; from is not null && i < W.Media.VisualTreeHelper.GetChildrenCount(from); i++)
            if (W.Media.VisualTreeHelper.GetChild(from, i) is var c && (c as T ?? Find<T>(c)) is { } hit) return hit;
        return null;
    }

    static Line? LineAt(WC.ItemsView w, int index) => index >= 0 && w.ItemsSource is W.Data.ICollectionView all && index < all.Count ? LineOf(all[index]) : null;

    /// <summary>The item is a wrapper of MAUI that is not public. Its property "Item" is the line.</summary>
    static Line? LineOf(object? item) => item as Line ?? item?.GetType().GetProperty("Item")?.GetValue(item) as Line;
}
