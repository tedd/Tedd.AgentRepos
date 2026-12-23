using AgentRepos.App.WinUI;
using AgentRepos.Core;
using Microsoft.AspNetCore.Components.WebView;
using Microsoft.AspNetCore.Components.WebView.Maui;
using Microsoft.Web.WebView2.Core;

namespace AgentRepos.App;

/// <summary>Holds the browser with the user interface. All state is in singletons, so the browser can be closed while the window is hidden.</summary>
public partial class MainPage : ContentPage
{
    public static MainPage? Current { get; private set; }
    public Microsoft.UI.Xaml.Controls.WebView2? Browser { get; private set; }
    DateTime _lastFailure;

    public MainPage()
    {
        InitializeComponent();
        Current = this;
        OpenBrowser();
    }

    /// <returns>False when the browser is open already.</returns>
    public bool OpenBrowser()
    {
        if (Content is not null) return false;
        var v = new BlazorWebView { HostPage = "wwwroot/index.html" };
        v.RootComponents.Add(new RootComponent { Selector = "#app", ComponentType = MauiProgram.StartupError is null ? typeof(Components.Routes) : typeof(Components.StartupFailure) });
        // For links that come around the filter of the chat text.
        v.UrlLoading += (_, e) => { if (e.Url.Scheme is not ("https" or "http")) e.UrlLoadingStrategy = UrlLoadingStrategy.CancelLoad; };
        v.BlazorWebViewInitialized += (_, e) =>
        {
            Browser = e.WebView;
            e.WebView.CoreWebView2.ProcessFailed += (_, f) => OnProcessFailed(e.WebView, f);
            // app.js reports the errors of the page. Blazor writes them only to the console of the browser, and ignores this message.
            e.WebView.CoreWebView2.WebMessageReceived += (_, m) => { if (m.TryGetWebMessageAsString() is { } t && t.StartsWith("error:", StringComparison.Ordinal)) AppLog.Warn("page", t[6..]); };
            e.WebView.DefaultBackgroundColor = Microsoft.UI.Colors.Transparent;
            var s = e.WebView.CoreWebView2.Settings;
            s.AreBrowserAcceleratorKeysEnabled = false;
            s.IsStatusBarEnabled = false;
            s.IsZoomControlEnabled = true;
            Desktop.ApplyTheme(MauiProgram.Settings?.Current.Theme ?? "auto");
        };
        Content = v;
        return true;
    }

    public void CloseBrowser()
    {
        var v = Content as BlazorWebView;
        Content = null;
        v?.Handler?.DisconnectHandler();
        Browser?.Close();   // without this the renderer process stays, and every new browser adds one
        Browser = null;
    }

    /// <summary>WebView2 stays blank when its browser or renderer process ends. The page starts again with its last address.</summary>
    void OnProcessFailed(Microsoft.UI.Xaml.Controls.WebView2 w, CoreWebView2ProcessFailedEventArgs f)
    {
        AppLog.Warn("browser", $"{f.ProcessFailedKind}, {f.Reason}, exit code {f.ExitCode}");
        if (f.ProcessFailedKind is not (CoreWebView2ProcessFailedKind.BrowserProcessExited or CoreWebView2ProcessFailedKind.RenderProcessExited)) return;
        Desktop.OnUi(() =>
        {
            if (w != Browser) return;
            CloseBrowser();
            var wait = _lastFailure.AddSeconds(10) - DateTime.UtcNow;
            _lastFailure = DateTime.UtcNow;
            if (wait > TimeSpan.Zero) Dispatcher.DispatchDelayed(wait, Reopen); else Reopen(); // not at once when it ends again and again
        });
    }

    void Reopen() { if (Desktop.IsVisible) OpenBrowser(); }
}
