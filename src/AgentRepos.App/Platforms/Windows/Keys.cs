using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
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
        root.KeyDown += (_, e) =>
        {
            // "/" also goes to the search field, but not while the user writes.
            if (e.Key == (VirtualKey)0xBF && FocusManager.GetFocusedElement(root.XamlRoot) is not (Microsoft.UI.Xaml.Controls.TextBox or Microsoft.UI.Xaml.Controls.PasswordBox)) { e.Handled = true; find(); }
        };
        // The mouse button for "back".
        root.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, e) => { if (e.GetCurrentPoint(root).Properties.IsXButton1Pressed) { e.Handled = true; back(); } }), true);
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
