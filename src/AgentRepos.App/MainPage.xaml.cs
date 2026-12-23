using AgentRepos.App.WinUI;
using Microsoft.AspNetCore.Components.WebView;
using Microsoft.AspNetCore.Components.WebView.Maui;

namespace AgentRepos.App;

/// <summary>Holds the browser with the user interface. All state is in singletons, so the browser can be closed while the window is hidden.</summary>
public partial class MainPage : ContentPage
{
    public static MainPage? Current { get; private set; }
    public Microsoft.UI.Xaml.Controls.WebView2? Browser { get; private set; }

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
}
