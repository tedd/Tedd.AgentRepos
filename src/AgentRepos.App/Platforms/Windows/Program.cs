using System.Security.Cryptography;
using System.Text;
using AgentRepos.Core;
using AgentRepos.Core.Storage;
using Microsoft.UI.Dispatching;
using Microsoft.Windows.AppLifecycle;

namespace AgentRepos.App.WinUI;

public static class Program
{
    [STAThread]
    static int Main()
    {
        AppLog.Start(Path.Combine(AppFolders.Data, "logs"));
        // MAUI ignores BlazorWebViewInitializingEventArgs.UserDataFolder on Windows, but WebView2 reads this variable.
        // Without it the browser data goes beside the exe, which can be a read-only folder.
        if (Environment.GetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER") is null)
            Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", Path.Combine(AppFolders.Data, "WebView2"));
        WinRT.ComWrappersSupport.InitializeComWrappers();

        // One instance per data folder. A second start brings the first one to the front.
        var profile = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(AppFolders.Data.ToLowerInvariant())))[..12];
        var main = AppInstance.FindOrRegisterForKey("AgentRepos-" + profile);
        if (!main.IsCurrent)
        {
            var e = AppInstance.GetCurrent().GetActivatedEventArgs();
            // Not on this thread: it is a single-threaded apartment without a message loop, so an await would hang.
            Task.Run(() => main.RedirectActivationToAsync(e).AsTask()).GetAwaiter().GetResult();
            return 0;
        }
        main.Activated += (_, e) => Desktop.OnActivated(e);

        Microsoft.UI.Xaml.Application.Start(_ =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            new App();
        });
        return 0;
    }
}
