namespace AgentRepos.App.Pages;

public sealed class QuotaLine(string window, QuotaRow r) : Line<QuotaRow>(window, r);

/// <summary>One agent: what it does now, its chats and tokens, and what is left of its quota.</summary>
public partial class AgentCard : ContentView
{
    readonly LineList _quota = [];

    public AgentCard()
    {
        InitializeComponent();
        BindableLayout.SetItemsSource(Quota, _quota);
    }

    public void Show(AgentStatus a)
    {
        BindingContext = AgentTexts.Read(a);
        _quota.Set([.. a.Totals is null ? [] : AgentTexts.CurrentQuota(a.Totals).Select(q => new QuotaLine(q.Window, AgentTexts.Quota(q)))]);
        Quota.IsVisible = _quota.Count > 0;
    }
}
