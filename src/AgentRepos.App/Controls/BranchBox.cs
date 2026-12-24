using Microsoft.Maui.Handlers;
using Microsoft.UI.Dispatching;
using W = Microsoft.UI.Xaml;
using WC = Microsoft.UI.Xaml.Controls;

namespace AgentRepos.App.Controls;

/// <summary>
/// A field for the names of one or more branches, with commas between them. It offers the names that exist.
/// The text of the user stays until they leave the field or press Enter, also when the program sets <see cref="Text"/> in this time.
/// </summary>
public sealed class BranchBox : View
{
    public static readonly BindableProperty TextProperty = BindableProperty.Create(nameof(Text), typeof(string), typeof(BranchBox), "");
    public static readonly BindableProperty PlaceholderProperty = BindableProperty.Create(nameof(Placeholder), typeof(string), typeof(BranchBox), "");
    public static readonly BindableProperty NamesProperty = BindableProperty.Create(nameof(Names), typeof(Func<IReadOnlyList<string>>), typeof(BranchBox));

    public string Text { get => (string)GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public string Placeholder { get => (string)GetValue(PlaceholderProperty); set => SetValue(PlaceholderProperty, value); }
    /// <summary>All names that exist. Asked only when the field opens its list.</summary>
    public Func<IReadOnlyList<string>>? Names { get => (Func<IReadOnlyList<string>>?)GetValue(NamesProperty); set => SetValue(NamesProperty, value); }

    /// <summary>The user finished another text.</summary>
    public event EventHandler<string>? Committed;
    internal void Commit(string text)
    {
        if (text == Text) return;
        SetValueFromRenderer(TextProperty, text);
        Committed?.Invoke(this, text);
    }
}

sealed class BranchBoxHandler() : ViewHandler<BranchBox, WC.AutoSuggestBox>(Map)
{
    static readonly PropertyMapper<BranchBox, BranchBoxHandler> Map = new(ViewMapper)
    {
        [nameof(BranchBox.Text)] = (h, v) => { if (!h.IsWriting) h.Show(v.Text); },
        [nameof(BranchBox.Placeholder)] = (h, v) => h.PlatformView.PlaceholderText = v.Placeholder
    };
    /// <summary>The line whose text the user changes now. A list can give the field to another line.</summary>
    object? _line;
    bool _changed, _focused;
    long _closed;
    /// <summary>A click on a name gives the focus to the list, and Windows reports the choice a moment after the list closed. So this waits before the text counts as finished.</summary>
    DispatcherQueueTimer? _left;
    /// <summary>The text box of Windows in this field.</summary>
    WC.Control? _text;
    bool IsWriting => _changed && _line == VirtualView.BindingContext;

    protected override WC.AutoSuggestBox CreatePlatformView() => new() { FontSize = 13, MinWidth = 0, UpdateTextOnSelect = false, CornerRadius = new(4) };

    protected override void ConnectHandler(WC.AutoSuggestBox b)
    {
        base.ConnectHandler(b);
        _left = b.DispatcherQueue.CreateTimer();
        _left.Interval = TimeSpan.FromMilliseconds(150);
        _left.IsRepeating = false;
        _left.Tick += (_, _) => Leave();
        b.TextChanged += OnText;
        b.QuerySubmitted += OnSubmit;
        b.GotFocus += OnFocus;
        b.LostFocus += OnLeave;
        b.KeyDown += OnKey;
        Desktop.VisibilityChanged += OnHide;
        _closed = b.RegisterPropertyChangedCallback(WC.AutoSuggestBox.IsSuggestionListOpenProperty, OnList);
    }

    protected override void DisconnectHandler(WC.AutoSuggestBox b)
    {
        _left!.Stop();
        b.TextChanged -= OnText;
        b.QuerySubmitted -= OnSubmit;
        b.GotFocus -= OnFocus;
        b.LostFocus -= OnLeave;
        b.KeyDown -= OnKey;
        Desktop.VisibilityChanged -= OnHide;
        b.UnregisterPropertyChangedCallback(WC.AutoSuggestBox.IsSuggestionListOpenProperty, _closed);
        base.DisconnectHandler(b);
    }

    void Show(string text) { if (PlatformView.Text != text) PlatformView.Text = text; }

    void OnText(WC.AutoSuggestBox b, WC.AutoSuggestBoxTextChangedEventArgs e)
    {
        // Windows reports the text some time later. It can be stored already.
        if (e.Reason != WC.AutoSuggestionBoxTextChangeReason.UserInput || b.Text == VirtualView.Text) return;
        (_changed, _line) = (true, VirtualView.BindingContext);
        if (_focused) Offer();
    }

    void Offer()
    {
        PlatformView.ItemsSource = BranchNames.Offer(PlatformView.Text, VirtualView.Names?.Invoke() ?? [], _changed);
        PlatformView.IsSuggestionListOpen = true;
    }

    /// <summary>Enter, or a click on a name of the list.</summary>
    void OnSubmit(WC.AutoSuggestBox b, WC.AutoSuggestBoxQuerySubmittedEventArgs e)
    {
        if (e.ChosenSuggestion is string name)
        {
            Show(BranchNames.Choose(b.Text, name, _changed));
            (_changed, _line) = (true, VirtualView.BindingContext);
            b.Focus(W.FocusState.Programmatic);
        }
        Commit();
    }

    void OnFocus(object sender, W.RoutedEventArgs e)
    {
        if (_focused) return;
        _focused = true;
        _text = e.OriginalSource as WC.Control;
        // Not for the Tab key: a list that opens would be in the way.
        if (_text?.FocusState == W.FocusState.Pointer) Offer();
    }

    void OnLeave(object sender, W.RoutedEventArgs e) => _left!.Start();

    /// <summary>The list can close without a choice while it has the focus.</summary>
    void OnList(W.DependencyObject sender, W.DependencyProperty p) { if (!PlatformView.IsSuggestionListOpen) _left!.Start(); }

    void Leave()
    {
        if (!_focused || PlatformView.XamlRoot is { } root && W.Input.FocusManager.GetFocusedElement(root) is { } now && (now is WC.ListViewItem or WC.ListView || now.Equals(_text))) return;
        _focused = false;
        Commit();
    }

    /// <summary>The window closes to the notification area, and the field keeps the focus.</summary>
    void OnHide() { if (_focused && !Desktop.IsVisible) Commit(); }

    void OnKey(object sender, W.Input.KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Down || PlatformView.IsSuggestionListOpen) return;
        e.Handled = true;
        Offer();
    }

    void Commit()
    {
        PlatformView.IsSuggestionListOpen = false;
        bool other = _changed && !IsWriting;
        (_changed, _line) = (false, null);
        if (other) { Show(VirtualView.Text); return; }
        var text = BranchNames.ToText(BranchNames.Parse(PlatformView.Text));
        Show(text);
        VirtualView.Commit(text);
    }
}
