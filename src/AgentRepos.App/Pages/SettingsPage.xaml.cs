namespace AgentRepos.App.Pages;

/// <summary>Settings in two parts. The list of repositories can be long, so the other settings have their own part and are never below it.</summary>
public partial class SettingsPage : Screen
{
    const double MaxWidth = 1108;
    static Task _changes = Task.CompletedTask;
    /// <summary>Made at its first use.</summary>
    AppOptions? _options;

    public SettingsPage()
    {
        InitializeComponent();
        Parts.Items = [new("repos", "Repositories"), new("app", "Agents, pop-ups and window")];
    }

    public override VisualElement? SearchField => Repos.IsVisible ? Repos.SearchField : null;

    /// <summary>One change after the other, and not on the thread of the window: a repository whose result is stored now can hold the settings for some time.</summary>
    internal static Task ChangeAsync(Action change) => _changes = _changes.ContinueWith(_ => change(), TaskScheduler.Default);

    protected override void OnOpen()
    {
        Select(Route["part"] == "app" ? "app" : "repos");
        Repos.Open();
        // The user can switch the pop-ups on in Windows while the app runs.
        Task.Run(() => { if (Toasts.UpdateState()) Desktop.OnUi(Refresh); });
    }

    protected override void OnLeave() => Repos.Leave();

    public override void Refresh()
    {
        SaveText.Text = Engine.Settings.SaveProblem;
        SaveNote.IsVisible = SaveText.Text is not null;
        if (Repos.IsVisible) Repos.Refresh(); else _options!.Refresh();
    }

    void OnPart(string part)
    {
        Nav.Replace(Nav.Current.With(("part", part == "repos" ? null : part)));
        Select(part);
        Refresh();
    }

    void Select(string part)
    {
        bool app = part == "app";
        if (app && _options is null) { _options = new(); Grid.SetRow(_options, 2); Body.Add(_options); }
        Parts.Selected = part;
        Repos.IsVisible = !app;
        if (_options is not null) _options.IsVisible = app;
    }

    /// <summary>Long lines are hard to read, so the page does not use all of a wide window.</summary>
    protected override void OnSizeAllocated(double width, double height)
    {
        base.OnSizeAllocated(width, height);
        if (width > 0) Body.WidthRequest = Math.Min(width, MaxWidth);
    }
}
