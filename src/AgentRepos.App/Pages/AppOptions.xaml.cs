namespace AgentRepos.App.Pages;

public sealed record AgentSetRow(string Agent, bool Tracked, string Detail, string? State, string? Icon, BadgeKind Kind, string? Tip)
{
    public string Name => AgentIds.DisplayName(Agent);
    public string CheckId => "track-" + Agent;
}
public sealed class AgentSetLine(AgentSetRow r) : Line<AgentSetRow>(r.Agent, r);

/// <summary>The settings that do not belong to one repository, and the state of the app.</summary>
public partial class AppOptions : ContentView
{
    static readonly (string Text, Func<NotificationSettings, bool> Get, Func<NotificationSettings, bool, NotificationSettings> Set)[] KindsOfPopUp =
    [
        ("New branch", n => n.BranchCreated, (n, on) => n with { BranchCreated = on }),
        ("New worktree", n => n.WorktreeCreated, (n, on) => n with { WorktreeCreated = on }),
        ("New commits, push or merge", n => n.BranchUpdated, (n, on) => n with { BranchUpdated = on }),
        ("Uncommitted files, or commits without a branch, in a worktree", n => n.WorktreeUpdated, (n, on) => n with { WorktreeUpdated = on }),
        ("Branch or worktree removed", n => n.Removed, (n, on) => n with { Removed = on })
    ];
    static readonly (string Key, string Text)[] Themes = [("auto", "As in Windows"), ("light", "Light"), ("dark", "Dark")];

    static TrackerEngine Engine => MauiProgram.Engine!;
    static AppSettings S => Engine.Settings.Current;
    static string AppVersion => typeof(MauiProgram).Assembly.GetName().Version!.ToString(3);

    readonly LineList _agents = [];
    readonly List<(int Hours, string Text)> _idle = [(4, "4 hours"), (12, "12 hours"), (24, "1 day"), (72, "3 days"), (168, "1 week")];

    public AppOptions()
    {
        InitializeComponent();
        BindableLayout.SetItemsSource(AgentList, _agents);
        foreach (var k in KindsOfPopUp)
        {
            var c = new Check { Text = k.Text };
            c.Toggled += (_, on) => Change(s => s with { Notifications = k.Set(s.Notifications, on) });
            Kinds.Add(c);
        }
        // The file of the settings can have another number.
        if (!_idle.Exists(i => i.Hours == S.IdleHours)) { _idle.Add((S.IdleHours, ItemText.Count(S.IdleHours, "hour"))); _idle.Sort(); }
        Idle.ItemsSource = _idle.ConvertAll(i => i.Text);
        Theme.ItemsSource = Array.ConvertAll(Themes, t => t.Text);
        Folder.Text = AppFolders.Data;
        Version.Text = AppVersion;
        LookForUpdates.IsEnabled = Look.IsVisible = Updates.Updater is not null;
        NoUpdates.IsVisible = Updates.Updater is null;
        StartWithWindows.IsEnabled = Desktop.CanStartWithWindows;
        NoStart.IsVisible = !Desktop.CanStartWithWindows;
    }

    public void Refresh()
    {
        var agents = Engine.Agents;
        _agents.Set([.. agents.Select(a => new AgentSetLine(RowOf(a)))]);

        var n = S.Notifications;
        NotifyAll.IsChecked = n.Enabled;
        for (int i = 0; i < KindsOfPopUp.Length; i++)
        {
            var c = (Check)Kinds[i];
            c.IsChecked = KindsOfPopUp[i].Get(n);
            c.IsEnabled = n.Enabled;
        }
        TestPopUp.IsEnabled = Toasts.Problem is null;
        PopUpProblem.Text = Toasts.Problem;
        PopUpProblem.IsVisible = Toasts.Problem is not null;
        ToolTipProperties.SetText(PopUpProblem, Toasts.Problem ?? "");

        Idle.SelectedIndex = _idle.FindIndex(i => i.Hours == S.IdleHours);
        Theme.SelectedIndex = Array.FindIndex(Themes, t => t.Key == S.Theme);
        CloseToTray.IsChecked = S.CloseToTray;
        StartWithWindows.IsChecked = S.StartWithWindows;
        LookForUpdates.IsChecked = S.LookForUpdates;
        StartIsOff.IsVisible = S.StartWithWindows && Desktop.CanStartWithWindows && Desktop.IsAutostartOffInWindows;

        var volumes = Engine.MonitorStatus;
        Detection.Text = volumes.Count == 0 ? "Not started. It starts with the first monitored repository." : string.Join("\n", volumes.OrderBy(v => v.Volume, StringComparer.OrdinalIgnoreCase).Select(v => $"{v.Volume} {v.Method}{(v.Problem is null ? "" : ": " + v.Problem)}"));
        var unread = agents.Where(a => a is { Tracked: true, Probe.Found: true, LastSync: null }).Select(a => AgentIds.DisplayName(a.Agent)).ToList();
        IndexState.Text = Format.Number(agents.Sum(a => (long)(a.Totals?.Conversations ?? 0))) + " chats" + (unread.Count == 0 ? "" : ". Not all are read yet: " + string.Join(", ", unread))
            + "\n" + (MauiProgram.Ui!.Coverage.Text ?? "All monitored repositories are read.");
    }

    static AgentSetRow RowOf(AgentStatus a)
    {
        AgentSetRow Row(string? state, string? icon = null, BadgeKind kind = BadgeKind.Plain, string? tip = null) => new(a.Agent, a.Tracked, a.Probe.Detail, state, icon, kind, tip);
        return a is { Tracked: true, Probe.Found: false } ? Row("not found", kind: BadgeKind.Info)
            : a.Error is not null ? Row("read failed", "warning", BadgeKind.Warning, a.Error)
            : a.Progress is { } p ? Row("reading" + (p.Total > 0 ? $" {100L * p.Done / p.Total} %" : ""), tip: p.Stage)
            : Row(a.LastSync is null ? null : "read " + Format.Ago(a.LastSync));
    }

    async void Change(Func<AppSettings, AppSettings> change)
    {
        await SettingsPage.ChangeAsync(() => Engine.Settings.Update(change));
        Refresh();
    }

    void OnAgent(object? sender, bool on)
    {
        var agent = ((AgentSetLine)((BindableObject)sender!).BindingContext).Data.Agent;
        Change(s => s with { Agents = s.Agents.SetItem(agent, on) });
    }

    void OnNotify(object? sender, bool on) => Change(s => s with { Notifications = s.Notifications with { Enabled = on } });
    void OnCloseToTray(object? sender, bool on) => Change(s => s with { CloseToTray = on });
    void OnStartWithWindows(object? sender, bool on) => Change(s => s with { StartWithWindows = on });
    void OnLookForUpdates(object? sender, bool on) => Change(s => s with { LookForUpdates = on });

    /// <summary>A newer version shows the question at the top of the window.</summary>
    async void OnLook(object? sender, EventArgs e)
    {
        Look.IsEnabled = false;
        Version.Text = AppVersion + ". Asking GitHub…";
        try { Version.Text = AppVersion + (await Updates.Updater!.LookAsync(byUser: true) is { } r ? $". Version {r.Version} is available." : ". This is the newest version."); }
        catch (Exception ex) { AppLog.Warn("update", ex.Message); Version.Text = AppVersion + ". GitHub did not answer: " + ex.Message; }
        Look.IsEnabled = true;
    }

    static void OnTest(object? sender, EventArgs e) => Toasts.Show("AgentRepos", "This is a test.", null, "activity", "test");
    static void OnFolder(object? sender, EventArgs e) => _ = MauiProgram.Ui!.OpenPathAsync(AppFolders.Data);

    // A Picker reports a change by the program too. Then the setting has the value already.
    void OnIdle(object? sender, EventArgs e) { if (Idle.SelectedIndex >= 0 && _idle[Idle.SelectedIndex].Hours is var h && h != S.IdleHours) Change(s => s with { IdleHours = h }); }
    void OnTheme(object? sender, EventArgs e) { if (Theme.SelectedIndex >= 0 && Themes[Theme.SelectedIndex].Key is var t && t != S.Theme) Change(s => s with { Theme = t }); }
}
