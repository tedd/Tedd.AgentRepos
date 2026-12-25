using System.Diagnostics;
using System.Text.Json;
using AgentRepos.AppParts;
using AgentRepos.Core;
using AgentRepos.Core.Storage;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.Win32;
using Windows.Graphics;

namespace AgentRepos.App.WinUI;

/// <summary>The native side of the app: window, notification area, activation by a second start or a pop-up, theme and folder picker.</summary>
static class Desktop
{
    /// <summary>When the window stays hidden for this time, the app gives memory back that it needs only for the pages.</summary>
    static readonly TimeSpan FreeMemoryAfter = TimeSpan.FromMinutes(1);

    static Microsoft.UI.Xaml.Window? _window;
    static AppWindow? _app;
    static nint _hwnd;
    static DispatcherQueue? _ui;
    static TrayIcon? _tray;
    static DispatcherQueueTimer? _hiddenTimer;
    static bool _exiting;
    static string? _pendingRoute = Program.Command.Route;
    /// <summary>The window waits in the taskbar for the icon, and hides then.</summary>
    static bool _hideLater;
    static volatile string _tip = "AgentRepos";

    /// <summary>A page that a pop-up or the command line asks for. Raised on the UI thread.</summary>
    public static event Action<string>? RouteRequested;
    public static event Action? VisibilityChanged;
    public static bool IsVisible { get; private set; }
    /// <summary>The window exists. Before that an error must end the app, because nothing would be there to see.</summary>
    public static bool IsStarted => IsVisible || _tray is not null;
    /// <summary>The user works in this window now.</summary>
    public static bool IsActive { get; private set; }

    public static string? TakePendingRoute() { var r = _pendingRoute; _pendingRoute = null; return r; }
    public static void OnUi(Action work) => _ui?.TryEnqueue(() => Safe.Run(work));

    // ---------- window ----------

    sealed record Placement(int X, int Y, int Width, int Height, bool Maximized);
    static string PlacementFile => Path.Combine(AppFolders.Data, "window.json");

    public static void OnWindowCreated(Microsoft.UI.Xaml.Window w)
    {
        _window = w; _app = w.AppWindow; _ui = w.DispatcherQueue;
        _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(w);
        RestorePlacement();
        SetMinimum();
        _app.Changed += (_, _) => { SetMinimum(); SeeMinimized(); }; // the scale changes with the display
        w.Activated += (_, e) =>
        {
            IsActive = e.WindowActivationState != Microsoft.UI.Xaml.WindowActivationState.Deactivated;
            // The user can come back from the Windows settings. VisibilityChanged lets the page show the new state.
            if (IsActive) Task.Run(() => { if (Toasts.UpdateState()) OnUi(() => VisibilityChanged?.Invoke()); });
        };
        _app.Closing += (_, e) =>
        {
            SavePlacement();
            if (_exiting) return;
            e.Cancel = true;
            if (MauiProgram.Settings is { Current.CloseToTray: true }) Hide(); else Exit();
        };
        _hiddenTimer = _ui.CreateTimer();
        _hiddenTimer.Interval = FreeMemoryAfter;
        _hiddenTimer.IsRepeating = false;
        _hiddenTimer.Tick += (_, _) => { if (!IsVisible) GC.Collect(2, GCCollectionMode.Aggressive, true, true); };

        // Queued before the tray window exists, so that a second start in this moment shows the window after it was hidden.
        if (Program.Command.Action is StartAction.Tray or StartAction.Hide) _ui.TryEnqueue(HideAtStart);
        // Without an engine there is no UiState that sets the text.
        if (MauiProgram.StartupError is not null) _tip = "AgentRepos cannot start";
        _tray = new TrayIcon(_tip, Path.Combine(AppContext.BaseDirectory, "appicon.ico"), () => Show(),
            [("Open AgentRepos", () => Show()), ("To-do list", () => Show("todo")), ("Exit", Exit)])
        {
            Received = text => { if (_exiting) return false; OnUi(() => Run(StartCommand.FromText(text))); return true; },
            Appeared = () => { if (_hideLater && _app.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized }) Hide(); _hideLater = false; },
            SessionEnds = EndSession
        };
        if (!_tray.Added) AppLog.Warn("tray", "The icon was not added, error " + _tray.LastError);

        ApplyTheme(MauiProgram.Settings?.Current.Theme ?? "auto");
        _colours = Microsoft.UI.System.ThemeSettings.CreateForWindowId(_app.Id);
        _colours.Changed += (_, _) => Safe.Run(ApplyContrast);
        ApplyContrast();
        // Else Windows paints them in the accent colour of the user. This grey is readable on both themes.
        if (AppWindowTitleBar.IsCustomizationSupported()) _app.TitleBar.ButtonInactiveForegroundColor = Windows.UI.Color.FromArgb(255, 125, 125, 130);
        if (MauiProgram.Settings is { } s) s.Changed += (old, now) => { if (old.Theme != now.Theme) OnUi(() => ApplyTheme(now.Theme)); if (old.StartWithWindows != now.StartWithWindows) SetAutostart(now.StartWithWindows); };
        RepairAutostart();
        IsVisible = true;
        Toasts.Start();
        if (Toasts.RouteOfStart() is { } route) OnUi(() => Show(route));
    }

    static Microsoft.UI.System.ThemeSettings? _colours;

    static void ApplyContrast()
    {
        // Also from one contrast theme to another one
        if (!_colours!.HighContrast && !Palette.Contrast) return;
        Palette.Contrast = _colours.HighContrast;
        Palette.Use(Application.Current!);
    }

    /// <summary>A minimized window is not visible either, so it needs no work and gets pop-ups.</summary>
    static void SeeMinimized()
    {
        bool visible = _app!.IsVisible && _app.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Minimized };
        if (_tray is null || visible == IsVisible) return;
        IsVisible = visible;
        VisibilityChanged?.Invoke();
    }

    static Box AreaOf(DisplayArea a) => new(a.WorkArea.X, a.WorkArea.Y, a.WorkArea.Width, a.WorkArea.Height);
    static double _minimumScale;

    static void SetMinimum()
    {
        double scale = Win32.GetDpiForWindow(_hwnd) / 96.0;
        if (scale == _minimumScale || _app!.Presenter is not OverlappedPresenter p) return;
        _minimumScale = scale;
        (p.PreferredMinimumWidth, p.PreferredMinimumHeight) = WindowSize.Minimum(AreaOf(DisplayArea.GetFromWindowId(_app.Id, DisplayAreaFallback.Nearest)), scale);
    }

    static void RestorePlacement()
    {
        Placement? s = null;
        try { if (File.Exists(PlacementFile)) s = JsonSerializer.Deserialize<Placement>(File.ReadAllText(PlacementFile)); }
        catch (Exception ex) { AppLog.Warn("window", "The last position was not read: " + ex.Message); }
        try
        {
            var display = s is null ? DisplayArea.Primary : DisplayArea.GetFromRect(new(s.X, s.Y, s.Width, s.Height), DisplayAreaFallback.Nearest);
            Win32.GetDpiForMonitor(Microsoft.UI.Win32Interop.GetMonitorFromDisplayId(display.DisplayId), 0, out uint dpi, out _);
            double scale = Math.Max(dpi, 96) / 96.0;
            var r = s is null ? WindowSize.First(AreaOf(display), scale) : WindowSize.Fit(new(s.X, s.Y, s.Width, s.Height), AreaOf(display), scale);
            _app!.MoveAndResize(new(r.X, r.Y, r.Width, r.Height));
            // On the way to a display with another scale Windows changes the size.
            if (_app.Size != new SizeInt32(r.Width, r.Height)) _app.MoveAndResize(new(r.X, r.Y, r.Width, r.Height));
            if (s is { Maximized: true } && _app.Presenter is OverlappedPresenter p) p.Maximize();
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
        _hideLater = false;
        if (route is not null) _pendingRoute = route;
        _app.Show();
        if (_app.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } p) p.Restore();
        _window.Activate();
        Win32.SetForegroundWindow(_hwnd);
        IsVisible = true;
        VisibilityChanged?.Invoke();
        // Without a page yet, the page takes the pending route when it is made.
        if (route is not null && RouteRequested is { } go) { _pendingRoute = null; go(route); }
    }

    /// <summary>After a failed start the window with the reason stays, because nothing is watched.</summary>
    static void HideAtStart() { if (MauiProgram.StartupError is null) Hide(); }

    static void Hide()
    {
        if (_tray is not { Added: true })
        {
            // Without the icon the user could not find the app again.
            _hideLater = true;
            (_app!.Presenter as OverlappedPresenter)?.Minimize();
            return;
        }
        _hideLater = false;
        _app!.Hide();
        IsVisible = IsActive = false;
        VisibilityChanged?.Invoke();
        _hiddenTimer?.Start();
    }

    public static void Exit() => Exit(update: true);

    /// <param name="update">Start the setup program when the user chose "Update when the app ends".</param>
    static void Exit(bool update)
    {
        if (_exiting) return;
        _exiting = true;
        SavePlacement();
        _app?.Hide(); // the stop can take some seconds, and the window does not answer then
        _tray?.Dispose();
        Toasts.Stop();
        MauiProgram.Stop();
        if (update) Updates.AtExit();
        Microsoft.UI.Xaml.Application.Current.Exit();
    }

    /// <summary>Windows does not close the window before it ends the process, so the state is saved here.</summary>
    static void EndSession()
    {
        if (_exiting) return;
        SavePlacement();
        MauiProgram.SaveNow();
        OnUi(() => Exit(update: false)); // for an installer that closes the app and waits for its end. Windows would also stop a setup program that starts now.
    }

    public static void SetTrayTip(string tip) { _tip = tip; OnUi(() => _tray?.SetTip(tip)); }

    /// <summary>What a second start asks for.</summary>
    static void Run(StartCommand c)
    {
        if (c.Action == StartAction.Exit) Exit(update: false); // a script wants to replace the files, or the app is being removed
        else if (c.Action == StartAction.Hide) Hide();
        else if (c.Action == StartAction.Show || c.Route is not null) Show(c.Route);
        // "--tray" asks for an app in the notification area, and it runs already.
    }

    // ---------- theme, folders, autostart ----------

    public static void ApplyTheme(string theme)
    {
        if (Microsoft.Maui.Controls.Application.Current is { } app)
            app.UserAppTheme = theme switch { "light" => AppTheme.Light, "dark" => AppTheme.Dark, _ => AppTheme.Unspecified };
    }

    public static async Task<string?> PickFolderAsync()
    {
        var p = new Microsoft.Windows.Storage.Pickers.FolderPicker(_app!.Id);
        return (await p.PickSingleFolderAsync())?.Path;
    }

    /// <summary>With its path, because Windows searches the current folder first, and that can be a repository.</summary>
    static readonly string Explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");

    /// <summary>Opens a folder in Explorer, or selects a file. Returns false when the path is gone.</summary>
    public static bool OpenInExplorer(string path)
    {
        try
        {
            if (Directory.Exists(path)) Process.Start(new ProcessStartInfo(Explorer) { ArgumentList = { path } })?.Dispose();
            else if (File.Exists(path)) Process.Start(new ProcessStartInfo(Explorer, "/select,\"" + path + "\""))?.Dispose();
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

    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run", RunValue = "AgentRepos";

    /// <summary>False for the demo and for a second profile: Windows would start the app with the normal data.</summary>
    public static bool CanStartWithWindows { get; } = Autostart.Allowed(MauiProgram.IsDemo, Environment.GetEnvironmentVariable("AGENTREPOS_DATA"),
        Environment.GetEnvironmentVariable("AGENTREPOS_DATA", EnvironmentVariableTarget.User) ?? Environment.GetEnvironmentVariable("AGENTREPOS_DATA", EnvironmentVariableTarget.Machine));

    public static bool IsAutostartOffInWindows
    {
        get
        {
            try
            {
                using var states = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run");
                return Autostart.IsOffInWindows(states?.GetValue(RunValue) as byte[]);
            }
            catch (Exception ex) { AppLog.Warn("autostart", ex.Message); return false; }
        }
    }

    static void SetAutostart(bool on)
    {
        if (!CanStartWithWindows) return;
        try
        {
            using var run = Registry.CurrentUser.CreateSubKey(RunKey);
            if (on) run.SetValue(RunValue, Autostart.EntryOf(Environment.ProcessPath!)); else run.DeleteValue(RunValue, false);
        }
        catch (Exception ex) { AppLog.Error("autostart", ex); }
    }

    /// <summary>The user can start a new version from another folder. Then Windows must start this one too.</summary>
    static void RepairAutostart()
    {
        if (!CanStartWithWindows || MauiProgram.Settings is not { } s) return;
        try
        {
            using var run = Registry.CurrentUser.OpenSubKey(RunKey);
            if (Autostart.MustRepair(s.Current.StartWithWindows, run?.GetValue(RunValue) as string, Environment.ProcessPath!)) SetAutostart(true);
        }
        catch (Exception ex) { AppLog.Error("autostart", ex); }
    }
}
