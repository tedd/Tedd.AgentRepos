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
    /// <summary>Set the handler in XAML. In a list without one, Enter and the space key belong to the fields in the rows.</summary>
    public event Action<Line>? LineClicked;
    /// <summary>The right (true) or left arrow key on a line. In a tree these keys open and close.</summary>
    public event Action<Line, bool>? LineOpened;

    public static readonly BindableProperty PaddingProperty = BindableProperty.Create(nameof(Padding), typeof(Thickness), typeof(RowsView), default(Thickness));
    /// <summary>The space around the rows. The scroll bar stays at the edge. The header has no such space.</summary>
    public Thickness Padding { get => (Thickness)GetValue(PaddingProperty); set => SetValue(PaddingProperty, value); }

    public RowsView()
    {
        SelectionMode = SelectionMode.None;
        // The default brings the first row into view after each change. That call of MAUI comes later, and it ends the app when the rows are not made at that time.
        ItemsUpdatingScrollMode = ItemsUpdatingScrollMode.KeepScrollOffset;
        ItemTemplate = new ByClassName(this);
    }

    /// <summary>The control below reads the name of a row only when it makes the row. With a binding the name changes with the data.</summary>
    protected override void OnChildAdded(Element child)
    {
        base.OnChildAdded(child);
        if (child.BindingContext is Line && !child.IsSet(SemanticProperties.DescriptionProperty)) child.SetBinding(SemanticProperties.DescriptionProperty, static (Line l) => l.Name);
    }

    /// <summary>For example after a new filter. Not with ScrollTo of MAUI: see <see cref="ShowLine"/>.</summary>
    public void ScrollToTop() => Find<WC.ScrollViewer>(Handler?.PlatformView as WC.ItemsView)?.ChangeView(null, 0, null, disableAnimation: true);

    /// <summary>Scrolls to a line. The layout must know the new lines first: else ScrollTo of MAUI fails, or it loops without end.</summary>
    public void ShowLine(int index, ScrollToPosition position = ScrollToPosition.MakeVisible)
    {
        (Handler?.PlatformView as WC.ItemsView)?.UpdateLayout();
        ScrollTo(index, position: position, animate: false);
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

    /// <summary>The controls that have the events. MAUI can call a mapping more than one time.</summary>
    static readonly ConditionalWeakTable<WC.ItemsView, RowsView> s_ready = [];

    internal static void Setup()
    {
        CollectionViewHandler2.Mapper.AppendToMapping(nameof(LineClicked), (h, v) =>
        {
            if (v is not RowsView list || h.PlatformView is not WC.ItemsView w || !s_ready.TryAdd(w, list)) return;
            // MAUI does not let the keyboard focus into a list that is a tab stop: it cancels the change and sets the focus on a row a moment later.
            // So Tab does not come to the buttons in the header. And when the element with the focus is gone, Windows tries two times, which makes an error in MAUI that ends the app.
            // For a list that is no tab stop MAUI only cancels. Without the cancel, Windows finds the header and the rows itself.
            w.RegisterPropertyChangedCallback(WC.Control.IsTabStopProperty, (_, _) => w.IsTabStop = false);
            w.GettingFocus += (_, e) => { if (e.Cancel) e.Cancel = false; };
            w.KeyDown += (_, e) =>
            {
                if (e.Key is Windows.System.VirtualKey.Left or Windows.System.VirtualKey.Right && LineAt(w, w.CurrentItemIndex) is { } l) list.LineOpened?.Invoke(l, e.Key == Windows.System.VirtualKey.Right);
            };
            // MAUI has only a selection. The control below it has a click, which the keyboard and a screen reader can do too.
            if (list.LineClicked is null) return;
            w.IsItemInvokedEnabled = true;
            w.ItemInvoked += (_, e) => { if (LineOf(e.InvokedItem) is { } l) list.LineClicked?.Invoke(l); };
        });
        CollectionViewHandler2.Mapper.AppendToMapping(nameof(Padding), (h, v) =>
        {
            if (v is RowsView { Padding: var p } && h.PlatformView is WC.ItemsView w) w.Padding = new(p.Left, p.Top, p.Right, p.Bottom);
        });
    }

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
