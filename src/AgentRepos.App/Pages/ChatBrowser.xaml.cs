namespace AgentRepos.App.Pages;

/// <summary>The chats of all agents with a search: for all repositories, or for one.</summary>
public partial class ChatBrowser : ContentView
{
    public ChatBrowser() => InitializeComponent();

    public VisualElement? SearchField => null;

    /// <param name="repoId">Null for all repositories.</param>
    /// <param name="chat">The chat to show, or null for the last one.</param>
    public void Open(string? repoId, long? chat) { }
    public void Close() { }
    public void Refresh() { }
}
