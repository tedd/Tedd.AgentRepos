using AgentRepos.Core;

namespace AgentRepos.App.WinUI;

public partial class App : MauiWinUIApplication
{
    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) => AppLog.Error("window", e.Exception ?? new Exception(e.Message));
    }

    protected override MauiApp CreateMauiApp() => MauiProgram.CreateMauiApp();
}
