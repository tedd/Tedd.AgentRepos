using AgentRepos.AppParts;
using AgentRepos.Core;
using AgentRepos.Core.Storage;
using Microsoft.UI.Dispatching;

namespace AgentRepos.App.WinUI;

public static class Program
{
    /// <summary>What the arguments of this process ask for.</summary>
    internal static StartCommand Command { get; private set; } = new(StartAction.Show);
    static InstanceLock? _lock; // held until the process ends
    /// <summary>A click on a pop-up of another copy of the exe starts that copy.</summary>
    static readonly Lazy<string?> PopUpRoute = new(Toasts.RouteOfStart);

    [STAThread]
    static int Main(string[] args)
    {
        Command = StartCommand.Parse(args);
        AppLog.Start(Path.Combine(AppFolders.Data, "logs"));
        // Errors of work that nobody waits for. .NET reports them when it frees the memory.
        TaskScheduler.UnobservedTaskException += (_, e) => AppLog.Error("task", e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => { if (e.ExceptionObject is Exception x) AppLog.Error("crash", x); };
        // MAUI ignores BlazorWebViewInitializingEventArgs.UserDataFolder on Windows, but WebView2 reads this variable.
        // Without it the browser data goes beside the exe, which can be a read-only folder.
        if (Environment.GetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER") is null)
            Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", Path.Combine(AppFolders.Data, "WebView2"));
        WinRT.ComWrappersSupport.InitializeComWrappers();

        // One process per data folder. The demo has its own data in it.
        var file = Path.Combine(AppFolders.Data, MauiProgram.IsDemo ? "demo.lock" : "app.lock");
        switch (SingleInstance.Enter(Command, () => Take(file), c => Send(file, c), TimeSpan.FromSeconds(30)))
        {
            case StartResult.Done: return 0;
            case StartResult.NoAnswer:
                AppLog.Warn("start", "AgentRepos runs already, but it does not answer. Process " + InstanceLock.OwnerOf(file));
                if (Command.Action == StartAction.Show) Win32.MessageBoxW(0, "AgentRepos runs already, but it does not answer. End it in Task Manager and start it again.", "AgentRepos", 0x10030); // warning, in front
                return 1;
        }

        Microsoft.UI.Xaml.Application.Start(_ =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            new App();
        });
        return 0;
    }

    static bool Take(string file)
    {
        try { return (_lock = InstanceLock.TryTake(file)) is not null; }
        // The folder cannot be used at all. The index will not open either, and the window then shows the reason.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { AppLog.Error("start", e); return true; }
    }

    static bool Send(string file, StartCommand c)
    {
        if (InstanceLock.OwnerOf(file) is not (> 0 and var id)) return false;
        return TrayIcon.Send(id, (PopUpRoute.Value is { } route ? StartCommand.Open(route) : c).ToText());
    }
}
