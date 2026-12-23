using System.Diagnostics;
using System.Text.Json;
using AgentRepos.AppParts;
using AgentRepos.Core;
using AgentRepos.Core.Storage;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.Win32;
using Microsoft.Windows.AppLifecycle;
using Microsoft.Windows.AppNotifications;
using Windows.ApplicationModel.Activation;
using Windows.Graphics;

namespace AgentRepos.App.WinUI;

/// <summary>The native side of the app: window, notification area, activation by a second start or a pop-up, theme and folder picker.</summary>
static class Desktop
{
    /// <summary>The browser costs about 90 MB. It is closed when the window stays hidden for this time.</summary>
    static readonly TimeSpan CloseBrowserAfter = TimeSpan.FromMinutes(1);

    static Microsoft.UI.Xaml.Window? _window;
    static AppWindow? _app;
    static nint _hwnd;
    static DispatcherQueue? _ui;
    static TrayIcon? _tray;
    static DispatcherQueueTimer? _hiddenTimer;
    static bool _exiting;
    static string? _pendingRoute;

    /// <summary>A page that a pop-up or the command line asks for. Raised on the UI thread.</summary>
    public static event Action<string>? RouteRequested;
    public static event Action? VisibilityChanged;
    public static bool IsVisible { get; private set; }
    /// <summary>The user works in this window now.</summary>
    public static bool IsActive { get; private set; }

    public static string? TakePendingRoute() { var r = _pendingRoute; _pendingRoute = null; return r; }
    public static void OnUi(Action work) => _ui?.TryEnqueue(() => work());

    // ---------- window ----------

    sealed record Placement(int X, int Y, int Width, int Height, bool Maximized);
    static string PlacementFile => Path.Combine(AppFolders.Data, "window.json");

    public static void OnWindowCreated(Microsoft.UI.Xaml.Window w)
    {
        _window = w; _app = w.AppWindow; _ui = w.DispatcherQueue;
        _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(w);
        if (_app.Presenter is OverlappedPresenter min) (min.PreferredMinimumWidth, min.PreferredMinimumHeight) = (900, 560);
        RestorePlacement();
        w.Activated += (_, e) => IsActive = e.WindowActivationState != Microsoft.UI.Xaml.WindowActivationState.Deactivated;
        _app.Closing += (_, e) =>
        {
            SavePlacement();
            if (_exiting) return;
            e.Cancel = true;
            if (MauiProgram.Settings is { Current.CloseToTray: true } && _tray is { Added: true }) Hide(); else Exit();
        };
        _hiddenTimer = _ui.CreateTimer();
        _hiddenTimer.Interval = CloseBrowserAfter;
        _hiddenTimer.IsRepeating = false;
        _hiddenTimer.Tick += (_, _) => { if (!IsVisible) { MainPage.Current?.CloseBrowser(); GC.Collect(2, GCCollectionMode.Aggressive, true, true); } };

        _tray = new TrayIcon("AgentRepos", Path.Combine(AppContext.BaseDirectory, "appicon.ico"), () => Show(),
            [("Open AgentRepos", () => Show()), ("To-do list", () => Show("todo")), ("Exit", Exit)]);
        if (!_tray.Added) AppLog.Warn("tray", "The icon was not added, error " + _tray.LastError);

        ApplyTheme(MauiProgram.Settings?.Current.Theme ?? "auto");
        if (MauiProgram.Settings is { } s) s.Changed += (old, now) => { if (old.Theme != now.Theme) OnUi(() => ApplyTheme(now.Theme)); if (old.StartWithWindows != now.StartWithWindows) SetAutostart(now.StartWithWindows); };
        IsVisible = true;
        if (Environment.GetCommandLineArgs().Contains("--tray")) _ui.TryEnqueue(Hide);
        Toasts.Start();
        // A click on a pop-up can start the app.
        if (AppInstance.GetCurrent().GetActivatedEventArgs() is { Kind: ExtendedActivationKind.AppNotification } a) OnActivated(a);
    }

    static void RestorePlacement()
    {
        try
        {
            var area0 = DisplayArea.Primary.WorkArea;
            if (!File.Exists(PlacementFile))
            {
                int w = Math.Min(1500, area0.Width * 9 / 10), h = Math.Min(980, area0.Height * 9 / 10);
                _app!.MoveAndResize(new RectInt32(area0.X + (area0.Width - w) / 2, area0.Y + (area0.Height - h) / 2, w, h));
                return;
            }
            var s = JsonSerializer.Deserialize<Placement>(File.ReadAllText(PlacementFile))!;
            var r = new RectInt32(s.X, s.Y, s.Width, s.Height);
            // The monitor of the last run can be gone.
            var area = DisplayArea.GetFromRect(r, DisplayAreaFallback.Nearest).WorkArea;
            r.Width = Math.Clamp(r.Width, 700, Math.Max(700, area.Width));
            r.Height = Math.Clamp(r.Height, 500, Math.Max(500, area.Height));
            r.X = Math.Clamp(r.X, area.X, Math.Max(area.X, area.X + area.Width - r.Width));
            r.Y = Math.Clamp(r.Y, area.Y, Math.Max(area.Y, area.Y + area.Height - r.Height));
            _app!.MoveAndResize(r);
            if (s.Maximized && _app.Presenter is OverlappedPresenter p) p.Maximize();
        }
        catch (Exception ex) { AppLog.Warn("window", "The last position was not restored: " + ex.Message); }
    }

    static void SavePlacement()
    {
        try
        {
            var state = (_app!.Presenter as OverlappedPresenter)?.State;
            if (state == OverlappedPresenterState.Minimized) return;
            var now = new Placement(_app.Position.X, _app.Position.Y, _app.Size.Width, _app.Size.Height, state == OverlappedPresenterState.Maximized);
            // Keep the normal size of a maximized window.
            if (now.Maximized && File.Exists(PlacementFile) && JsonSerializer.Deserialize<Placement>(File.ReadAllText(PlacementFile)) is { } old) now = old with { Maximized = true };
            File.WriteAllText(PlacementFile, JsonSerializer.Serialize(now));
        }
        catch (Exception ex) { AppLog.Warn("window", "The position was not saved: " + ex.Message); }
    }

    public static void Show(string? route = null)
    {
        if (_app is null || _window is null) { _pendingRoute = route; return; }
        _hiddenTimer?.Stop();
        if (route is not null) _pendingRoute = route;
        bool reopened = MainPage.Current?.OpenBrowser() == true;
        _app.Show();
        if (_app.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } p) p.Restore();
        _window.Activate();
        Win32.SetForegroundWindow(_hwnd);
        IsVisible = true;
        VisibilityChanged?.Invoke();
        // A new browser takes the pending route when its first page renders.
        if (!reopened && route is not null && RouteRequested is { } go) { _pendingRoute = null; go(route); }
    }

    static void Hide()
    {
        _app!.Hide();
        IsVisible = IsActive = false;
        VisibilityChanged?.Invoke();
        _hiddenTimer?.Start();
    }

    public static void Exit()
    {
        if (_exiting) return;
        _exiting = true;
        SavePlacement();
        _tray?.Dispose();
        Toasts.Stop();
        MauiProgram.Stop();
        Microsoft.UI.Xaml.Application.Current.Exit();
    }

    public static void SetTrayTip(string tip) => OnUi(() => _tray?.SetTip(tip));

    // ---------- activation ----------

    /// <summary>Called on a background thread when the app is started again or a pop-up is clicked.</summary>
    public static void OnActivated(AppActivationArguments e)
    {
        string text = e.Data switch
        {
            ILaunchActivatedEventArgs l => l.Arguments,
            AppNotificationActivatedEventArgs n => Toasts.RouteOf(n.Argument) is { } r ? "--route=" + r : "",
            _ => ""
        };
        OnUi(() =>
        {
            if (text.Contains("--exit")) { Exit(); return; }
            if (text.Contains("--hide")) { Hide(); return; }
            int i = text.IndexOf("--route=", StringComparison.Ordinal);
            Show(i < 0 ? null : text[(i + 8)..].Trim('"', ' '));
        });
    }

    // ---------- theme, folders, autostart ----------

    public static void ApplyTheme(string theme)
    {
        if (Microsoft.Maui.Controls.Application.Current is { } app)
            app.UserAppTheme = theme switch { "light" => AppTheme.Light, "dark" => AppTheme.Dark, _ => AppTheme.Unspecified };
        if (MainPage.Current?.Browser?.CoreWebView2 is { } web)
            web.Profile.PreferredColorScheme = theme switch
            {
                "light" => Microsoft.Web.WebView2.Core.CoreWebView2PreferredColorScheme.Light,
                "dark" => Microsoft.Web.WebView2.Core.CoreWebView2PreferredColorScheme.Dark,
                _ => Microsoft.Web.WebView2.Core.CoreWebView2PreferredColorScheme.Auto
            };
    }

    public static async Task<string?> PickFolderAsync()
    {
        var p = new Microsoft.Windows.Storage.Pickers.FolderPicker(_app!.Id);
        return (await p.PickSingleFolderAsync())?.Path;
    }

    /// <summary>Opens a folder in Explorer, or selects a file. Returns false when the path is gone.</summary>
    public static bool OpenInExplorer(string path)
    {
        try
        {
            if (Directory.Exists(path)) Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { path } })?.Dispose();
            else if (File.Exists(path)) Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + path + "\""))?.Dispose();
            else return false;
            return true;
        }
        catch (Exception ex) { AppLog.Warn("explorer", ex.Message); return false; }
    }

    /// <summary>Opens a web page. Only http and https: the address comes from agent data.</summary>
    public static void OpenUrl(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "https" or "http")
            try { Process.Start(new ProcessStartInfo(u!.AbsoluteUri) { UseShellExecute = true })?.Dispose(); } catch (Exception ex) { AppLog.Warn("browser", ex.Message); }
    }

    static void SetAutostart(bool on)
    {
        try
        {
            using var run = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
            if (on) run.SetValue("AgentRepos", "\"" + Environment.ProcessPath + "\" --tray"); else run.DeleteValue("AgentRepos", false);
        }
        catch (Exception ex) { AppLog.Error("autostart", ex); }
    }
}
