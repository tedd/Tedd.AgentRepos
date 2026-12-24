using System.Globalization;

namespace AgentRepos.App.Pages;

public partial class ChatsPage : Screen
{
    public ChatsPage()
    {
        InitializeComponent();
        // "Back" then finds the same chat again.
        Browser.ChatOpened += id => { if (IsOpen) Nav.Replace(Nav.Current.With(("chat", id.ToString(CultureInfo.InvariantCulture)))); };
    }

    public override VisualElement? SearchField => Browser.SearchField;
    protected override void OnOpen() => Browser.Open(null, long.TryParse(Route["chat"], CultureInfo.InvariantCulture, out var id) ? id : null);
    protected override void OnLeave() => Browser.Close();
    public override void Refresh() => Browser.Refresh();
}
