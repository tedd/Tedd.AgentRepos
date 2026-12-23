using AgentRepos.Core;

namespace AgentRepos.App.WinUI;

public partial class App : MauiWinUIApplication
{
    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            AppLog.Error("window", e.Exception ?? new Exception(e.Message));
            // An error of one page must not end the app, because it also watches the repositories.
            e.Handled = Desktop.IsStarted;
        };
    }

    protected override MauiApp CreateMauiApp() => MauiProgram.CreateMauiApp();
}
