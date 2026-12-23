namespace AgentRepos.App.Controls;

/// <summary>The agents of a table row. A row of a list is used again for other data, so the icons stay and only change.</summary>
public sealed class AgentIcons : HorizontalStackLayout
{
    public static readonly BindableProperty MarksProperty = BindableProperty.Create(nameof(Marks), typeof(EqualList<AgentMark>), typeof(AgentIcons), propertyChanged: (b, _, _) => ((AgentIcons)b).Show());
    public EqualList<AgentMark>? Marks { get => (EqualList<AgentMark>?)GetValue(MarksProperty); set => SetValue(MarksProperty, value); }

    public AgentIcons()
    {
        Spacing = 3;
        VerticalOptions = LayoutOptions.Center;
    }

    void Show()
    {
        int n = Marks?.Count ?? 0;
        while (Count < n) Add(new AgentIcon());
        for (int i = 0; i < Count; i++)
        {
            var icon = (AgentIcon)this[i];
            icon.IsVisible = i < n;
            if (i >= n) continue;
            icon.Agent = Marks![i].Agent;
            ToolTipProperties.SetText(icon, Marks[i].Tip);
        }
    }
}
