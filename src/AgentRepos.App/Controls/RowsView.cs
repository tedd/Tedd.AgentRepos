using Microsoft.Maui.Controls.Handlers.Items2;

namespace AgentRepos.App.Controls;

/// <summary>
/// A list of <see cref="Line"/>. A click or Enter on a line raises <see cref="LineClicked"/>.
/// The template of a line is the resource with the name of its class, for example x:Key="RepoLine", in the page or in App.xaml.
/// </summary>
public sealed class RowsView : CollectionView
{
    public event Action<Line>? LineClicked;

    public RowsView()
    {
        SelectionMode = SelectionMode.None;
        // The default brings the first row into view after each change. In a list that is not on the screen this call of MAUI fails and ends the app.
        ItemsUpdatingScrollMode = ItemsUpdatingScrollMode.KeepScrollOffset;
        ItemTemplate = new ByClassName(this);
    }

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
        // In a list without a click, Enter and the space key belong to the fields in the rows.
        if (v is not RowsView list || list.LineClicked is null || h.PlatformView is not Microsoft.UI.Xaml.Controls.ItemsView w || w.IsItemInvokedEnabled) return;
        w.IsItemInvokedEnabled = true;
        // The item is a wrapper of MAUI that is not public. Its property "Item" is the line.
        w.ItemInvoked += (_, e) => { if ((e.InvokedItem as Line ?? e.InvokedItem?.GetType().GetProperty("Item")?.GetValue(e.InvokedItem)) is Line l) list.LineClicked?.Invoke(l); };
    });
}
