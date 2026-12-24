namespace AgentRepos.App.Pages;

/// <summary>The window when the engine did not start, for example because the index file is damaged.</summary>
public partial class StartFailedPage : ContentPage
{
    public StartFailedPage()
    {
        InitializeComponent();
        Reason.Text = MauiProgram.StartupError?.Message;
        Folder.Text = AppFolders.Data;
        Logs.Text = Path.Combine(AppFolders.Data, "logs");
    }

    static void OnFolder(object? sender, EventArgs e) => Desktop.OpenInExplorer(AppFolders.Data);
    static void OnExit(object? sender, EventArgs e) => Desktop.Exit();
}
