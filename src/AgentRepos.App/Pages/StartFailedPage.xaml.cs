namespace AgentRepos.App.Pages;

/// <summary>The window when the engine did not start, for example because the index file is damaged.</summary>
public partial class StartFailedPage : ContentPage
{
    public StartFailedPage()
    {
        InitializeComponent();
        Reason.Text = MauiProgram.StartupError?.Message;
        Help.Text = $"The data folder is {AppFolders.Data}. The log file is in its folder logs. If the index is damaged, exit the app and delete index.db. The app then reads the agent data again. Your settings stay.";
    }

    static void OnFolder(object? sender, EventArgs e) => Desktop.OpenInExplorer(AppFolders.Data);
    static void OnExit(object? sender, EventArgs e) => Desktop.Exit();
}
