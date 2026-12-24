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

    public RowsView()
    {
        SelectionMode = SelectionMode.None;
        // The other modes scroll to the start or to the end of the list at each change.
        ItemsUpdatingScrollMode = ItemsUpdatingScrollMode.KeepScrollOffset;
        ItemTemplate = new ByClassName(this);
    }

    /// <summary>The control below reads the name of a row only when it makes the row. With a binding the name changes with the data.</summary>
    protected override void OnChildAdded(Element child)
    {
        base.OnChildAdded(child);
        if (child.BindingContext is Line && !child.IsSet(SemanticProperties.DescriptionProperty)) child.SetBinding(SemanticProperties.DescriptionProperty, static (Line l) => l.Name);
    }

    public void ScrollToStart()
    {
        static WC.ScrollViewer? Find(W.DependencyObject d) => d as WC.ScrollViewer ?? Enumerable.Range(0, W.Media.VisualTreeHelper.GetChildrenCount(d)).Select(i => Find(W.Media.VisualTreeHelper.GetChild(d, i))).FirstOrDefault(s => s is not null);
        if (Handler?.PlatformView is W.DependencyObject list) Find(list)?.ChangeView(null, 0, null, true);
    }

    /// <summary>
    /// Moves the keyboard to a line that is on the screen. Wait for the end before the row that has the keyboard goes away:
    /// until the event comes, the control below thinks of the old row, and then it gives the keyboard to the first row of the list.
    /// </summary>
    public Task FocusLineAsync(Line line)
    {
        var view = ((IElementController)this).LogicalChildren.OfType<View>().FirstOrDefault(v => v.BindingContext == line)?.Handler?.PlatformView as W.DependencyObject;
        while (view is not (null or WC.ItemContainer)) view = W.Media.VisualTreeHelper.GetParent(view);
        if (view is not WC.ItemContainer row) return Task.CompletedTask;
        var done = new TaskCompletionSource();
        void OnFocus(object sender, W.RoutedEventArgs e) => done.TrySetResult();
        row.GotFocus += OnFocus;
        if (!row.Focus(W.FocusState.Programmatic)) done.TrySetResult();
        return Task.WhenAny(done.Task, Task.Delay(300)).ContinueWith(_ => row.GotFocus -= OnFocus, TaskScheduler.FromCurrentSynchronizationContext());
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
        if (v is not RowsView list || h.PlatformView is not WC.ItemsView w || w.IsItemInvokedEnabled) return;
        w.IsItemInvokedEnabled = true;
        // The item is a wrapper of MAUI that is not public. Its property "Item" is the line.
        w.ItemInvoked += (_, e) => { if ((e.InvokedItem as Line ?? e.InvokedItem?.GetType().GetProperty("Item")?.GetValue(e.InvokedItem)) is Line l) list.LineClicked?.Invoke(l); };
    });
}
