namespace AgentRepos.App.Pages;

/// <summary>Everything about one branch, worktree, stash or snapshot. The window shows it above the page.</summary>
public partial class ItemDialog : ContentView
{
    UiState.ItemRef? _item;

    public ItemDialog() => InitializeComponent();

    public void Show(UiState.ItemRef item)
    {
        _item = item;
        Refresh();
    }

    public void Refresh() => Title.Text = _item?.ItemKey;

    static void OnClose(object? sender, EventArgs e) => MauiProgram.Ui!.CloseItem();
}
