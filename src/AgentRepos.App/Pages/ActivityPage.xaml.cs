namespace AgentRepos.App.Pages;

public partial class ActivityPage : Screen
{
    public ActivityPage() => InitializeComponent();
    protected override void OnOpen() => List.Open(null);
    protected override void OnLeave() => List.Close();
    public override void Refresh() => List.Refresh();
}
