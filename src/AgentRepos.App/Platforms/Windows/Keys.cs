using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using KeyboardAccelerator = Microsoft.UI.Xaml.Input.KeyboardAccelerator;

namespace AgentRepos.App.WinUI;

/// <summary>The keys of the window, and the focus of its dialog.</summary>
static class Keys
{
    public static void Attach(VisualElement element, Action escape, Action find, Action back)
    {
        if (element.Handler?.PlatformView is not UIElement root) return;
        root.KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;
        void Add(VirtualKey key, VirtualKeyModifiers with, Action work)
        {
            var k = new KeyboardAccelerator { Key = key, Modifiers = with };
            k.Invoked += (_, e) => { e.Handled = true; work(); };
            root.KeyboardAccelerators.Add(k);
        }
        Add(VirtualKey.Escape, VirtualKeyModifiers.None, escape);
        Add(VirtualKey.F, VirtualKeyModifiers.Control, find);
        Add(VirtualKey.Left, VirtualKeyModifiers.Menu, back);
        // By the character: "/" is on another key in each country.
        root.CharacterReceived += (_, e) =>
        {
            // "/" also goes to the search field, but not while the user writes.
            if (e.Character == '/' && FocusManager.GetFocusedElement(root.XamlRoot) is not (Microsoft.UI.Xaml.Controls.TextBox or Microsoft.UI.Xaml.Controls.PasswordBox)) { e.Handled = true; find(); }
        };
        // The mouse button for "back".
        root.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, e) => { if (e.GetCurrentPoint(root).Properties.IsXButton1Pressed) { e.Handled = true; back(); } }), true);
    }

    /// <summary>Moves the focus to a search field and selects its text, so that new words replace the old ones.</summary>
    public static void GoTo(VisualElement? field)
    {
        if (field?.Handler?.PlatformView is not UIElement e) return;
        field.Focus();
        (FocusManager.GetFocusedElement(e.XamlRoot) as Microsoft.UI.Xaml.Controls.TextBox)?.SelectAll();
    }

    /// <summary>The element of each page that had the focus when the user left the page.</summary>
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<VisualElement, UIElement> s_last = [];

    /// <summary>The focus goes with the page: to the element that had it the last time, else to the first one. The side bar and the title bar keep it.</summary>
    /// <param name="parts">The parts of the window whose content goes away. A focus outside of them stays.</param>
    public static void TurnPage(VisualElement? from, VisualElement to, params VisualElement[] parts)
    {
        if (from?.Handler?.PlatformView is not UIElement old || to.Handler?.PlatformView is not UIElement next || FocusManager.GetFocusedElement(old.XamlRoot) is not UIElement now) return;
        bool Inside(object? part) { for (DependencyObject? e = now; e is not null; e = VisualTreeHelper.GetParent(e)) if (ReferenceEquals(e, part)) return true; return false; }
        if (Inside(old)) s_last.AddOrUpdate(from, now);
        if (!parts.Any(p => Inside(p.Handler?.PlatformView))) return;
        next.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (!to.IsVisible || s_last.TryGetValue(to, out var last) && last.Focus(FocusState.Programmatic)) return;
            (FocusManager.FindFirstFocusableElement(next) as UIElement)?.Focus(FocusState.Programmatic);
        });
    }

    /// <summary>Tells when the mouse or the focus goes into a part of the window, and when both are out of it.</summary>
    public static void WatchInside(VisualElement part, Action<bool> changed)
    {
        if (part.Handler?.PlatformView is not UIElement e) return;
        bool mouse = false, focus = false;
        void Tell() => changed(mouse || focus);
        e.PointerEntered += (_, _) => { mouse = true; Tell(); };
        e.PointerExited += (_, _) => { mouse = false; Tell(); };
        e.PointerCanceled += (_, _) => { mouse = false; Tell(); };
        e.GotFocus += (_, _) => { focus = true; Tell(); };
        e.LostFocus += (_, _) => { focus = false; Tell(); };
    }

    /// <summary>Moves the focus to the next row of a list, or from the last row to the one above it.</summary>
    public static void ToNextRow(VisualElement list)
    {
        if (list.Handler?.PlatformView is not UIElement root) return;
        var inside = new FindNextElementOptions { SearchRoot = root };
        if (FocusManager.TryMoveFocus(FocusNavigationDirection.Down, inside)) return;
        // The row itself can have the focus too, so the way up can need two steps.
        var row = Row();
        while (FocusManager.TryMoveFocus(FocusNavigationDirection.Up, inside) && Row() == row) { }

        ItemContainer? Row()
        {
            var e = FocusManager.GetFocusedElement(root.XamlRoot) as DependencyObject;
            while (e is not null and not ItemContainer) e = VisualTreeHelper.GetParent(e);
            return e as ItemContainer;
        }
    }

    /// <summary>Moves the focus into a dialog that covers the page, and keeps the Tab key in it.</summary>
    /// <returns>Gives the focus back to the element that had it.</returns>
    public static Action? FocusInside(VisualElement dialog)
    {
        if (dialog.Handler?.PlatformView is not UIElement root) return null;
        root.TabFocusNavigation = KeyboardNavigationMode.Cycle;
        var before = FocusManager.GetFocusedElement(root.XamlRoot) as UIElement;
        // The dialog gets its size first.
        root.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => (FocusManager.FindFirstFocusableElement(root) as UIElement)?.Focus(FocusState.Programmatic));
        return () => { if (before?.XamlRoot is not null) before.Focus(FocusState.Programmatic); };
    }
}
