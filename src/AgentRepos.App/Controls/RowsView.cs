using Microsoft.Maui.Controls.Handlers.Items2;

namespace AgentRepos.App.Controls;

/// <summary>
/// A list of <see cref="Line"/>. A click or Enter on a line raises <see cref="LineClicked"/>.
/// The template of a line is the resource with the name of its class, for example x:Key="RepoLine", in the page or in App.xaml.
/// </summary>
public sealed class RowsView : CollectionView
{
    public static readonly BindableProperty PaddingProperty = BindableProperty.Create(nameof(Padding), typeof(Thickness), typeof(RowsView), default(Thickness));

    /// <summary>Space around the rows. The scroll bar stays at the edge of the list.</summary>
    public Thickness Padding { get => (Thickness)GetValue(PaddingProperty); set => SetValue(PaddingProperty, value); }
    public event Action<Line>? LineClicked;

    public RowsView()
    {
        SelectionMode = SelectionMode.None;
        ItemTemplate = new ByClassName(this);
    }

    /// <summary>MAUI takes the name of a row for a screen reader from the line, but only when it makes the row. With this binding the name changes with the data.</summary>
    protected override void OnChildAdded(Element child)
    {
        base.OnChildAdded(child);
        if (child != Header) child.SetBinding(SemanticProperties.DescriptionProperty, new Binding("Data", stringFormat: "{0}"));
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

    internal static void Setup()
    {
        // MAUI has only a selection. The control below it has a click, which the keyboard and a screen reader can do too.
        CollectionViewHandler2.Mapper.AppendToMapping(nameof(LineClicked), (h, v) =>
        {
            if (v is not RowsView list || h.PlatformView is not Microsoft.UI.Xaml.Controls.ItemsView w || w.IsItemInvokedEnabled) return;
            w.IsItemInvokedEnabled = true;
            // The item is a wrapper of MAUI that is not public. Its property "Item" is the line.
            w.ItemInvoked += (_, e) => { if ((e.InvokedItem as Line ?? e.InvokedItem?.GetType().GetProperty("Item")?.GetValue(e.InvokedItem)) is Line l) list.LineClicked?.Invoke(l); };
            // MAUI does not let the keyboard focus into a list that is a tab stop: it cancels the change and sets the focus on a row a moment later.
            // So Tab does not come to the buttons in the header. And when the element with the focus is gone, Windows tries two times, which makes an error in MAUI that ends the app.
            // For a list that is no tab stop MAUI only cancels. Without the cancel, Windows finds the header and the rows itself.
            w.RegisterPropertyChangedCallback(Microsoft.UI.Xaml.Controls.Control.IsTabStopProperty, (_, _) => w.IsTabStop = false);
            w.GettingFocus += (_, e) => { if (e.Cancel) e.Cancel = false; };
        });
        CollectionViewHandler2.Mapper.AppendToMapping(nameof(Padding), (h, v) =>
        {
            if (v is RowsView { Padding: var p } && h.PlatformView is Microsoft.UI.Xaml.Controls.ItemsView w) w.Padding = new(p.Left, p.Top, p.Right, p.Bottom);
        });
    }
}
