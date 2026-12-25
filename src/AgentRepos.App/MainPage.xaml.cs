namespace AgentRepos.App;

/// <param name="Wide">False: there is room only for the picture. The words are in the tooltip, and a dot stands for the number.</param>
public sealed record SideRow(string Route, string? Icon, string Text, string? Count = null, BadgeKind Kind = BadgeKind.Plain, bool Unreadable = false, bool Selected = false, string? Tip = null, bool Wide = true)
{
    public bool HasIcon => Icon is not null;
    public bool HasCount => Wide && Count is not null;
    public bool HasDot => !Wide && Count is not null;
    public string? Hint => Wide ? Tip : Tip is null ? Text : Text + "\n" + Tip;
    public double Height => (HasIcon ? 34 : 29) * Cells.TextScale;
    public override string ToString() => Text + (Tip is null ? "" : ", " + Tip) + (Selected ? ", open" : "");
}
public sealed class SideLine(SideRow r) : Line<SideRow>(r.Route, r);

/// <param name="Icon">Null with <paramref name="Busy"/>.</param>
public sealed record FootRow(string Text, string? Icon, string? Tip = null, bool Wide = true)
{
    public bool Busy => Icon is null;
    public string? Hint => Wide ? Tip : Tip is null || Tip.Contains(Text) ? Tip ?? Text : Text + "\n" + Tip;
    public override string ToString() => Text;
}
public sealed class FootLine(string key, FootRow r) : Line<FootRow>(key, r);

public sealed record ToastRow(string Title, string Text, string? Agent, string Route) { public bool HasAgent => Agent is not null; public string? Icon => HasAgent ? null : Route.Length == 0 ? "info" : "branch"; }
public sealed class ToastLine(int id, ToastRow r) : Line<ToastRow>("" + id, r) { public int Id => id; }

/// <summary>The window: side bar, the open page, the dialog of an item and the messages.</summary>
public partial class MainPage : ContentPage
{
    static UiState Ui => MauiProgram.Ui!;
    static TrackerEngine Engine => MauiProgram.Engine!;

    readonly Dictionary<string, Screen> _screens = [];
    readonly LineList _nav = [], _repos = [], _foot = [], _toasts = [];
    readonly IDispatcherTimer _wait;
    Screen? _open;
    /// <summary>In a narrow window the side bar has only pictures, and the pages get its room.</summary>
    bool _wide = true;

    public MainPage()
    {
        InitializeComponent();
        NavList.ItemsSource = _nav;
        NavList.HeightRequest *= Cells.TextScale;
        RepoList.ItemsSource = _repos;
        BindableLayout.SetItemsSource(Foot, _foot);
        BindableLayout.SetItemsSource(Toasts, _toasts);

        // The engine reports each repository that it read. Some reports in a short time cause one refresh.
        _wait = Dispatcher.CreateTimer();
        _wait.Interval = TimeSpan.FromMilliseconds(120);
        _wait.IsRepeating = false;
        _wait.Tick += (_, _) => Safe.Run(Refresh);
        Ui.Changed += () => Dispatcher.Later(() => { if (!_wait.IsRunning) _wait.Start(); });
        Ui.ItemChanged += () => Dispatcher.Later(ShowItem);
        Nav.Changed += OnRoute;
        Desktop.RouteRequested += Nav.Go;
        Loaded += (_, _) => Keys.Attach(Root, OnEscape, () => { if (Ui.Item is null) Keys.GoTo(_open?.SearchField); }, Ui.Back);
        Toasts.Loaded += (_, _) => Keys.WatchInside(Toasts, on => Ui.InMessages = on);
        SizeChanged += (_, _) => Fit();
        // The page of the command line or of a pop-up, else the overview.
        Nav.Go(Desktop.TakePendingRoute() ?? "");
    }

    void OnRoute()
    {
        var r = Nav.Current;
        if (r["item"] is null) Ui.CloseItem(); // it belongs to the page before
        var name = r.Page is "todo" or "repo" or "chats" or "activity" or "settings" ? r.Page : "";
        if (!_screens.TryGetValue(name, out var next))
        {
            _screens[name] = next = name switch { "todo" => new TodoPage(), "repo" => new RepoPage(), "chats" => new ChatsPage(), "activity" => new ActivityPage(), "settings" => new SettingsPage(), _ => new OverviewPage() };
            Host.Children.Add(next);
        }
        if (_open != next) { Keys.TurnPage(_open, next, Host, Overlay); _open?.Leave(); _open = next; }
        next.Open(r);
        ReadSide();
    }

    void Refresh()
    {
        ReadSide();
        ReadMessages();
        SettingsProblem.Text = string.Join("\n", new[] { Engine.Settings.LoadProblem, Engine.Settings.SaveProblem }.Where(p => p is not null));
        SettingsNote.IsVisible = SettingsProblem.Text.Length > 0;
        _open?.Refresh();
        if (Overlay.IsVisible) Dialog.Refresh();
    }

    void Fit()
    {
        Toasts.WidthRequest = Math.Clamp(Width - 36, 200, 360);
        bool wide = Width >= 760;
        if (wide == _wide) return;
        _wide = wide;
        Root.ColumnDefinitions[0].Width = wide ? 236 : 52;
        RepoTitle.IsVisible = RepoList.IsVisible = wide;
        UpdateNote.Margin = SettingsNote.Margin = wide ? new(24, 8, 24, 0) : new(16, 8, 16, 0);
        ReadSide();
    }

    // ---------- side bar ----------

    void ReadSide()
    {
        var risks = Engine.Todo.Where(t => t.State == TodoState.Open && t.Urgency == Urgency.AtRisk).ToList();
        var per = risks.CountBy(t => t.RepoId).ToDictionary();
        var page = Nav.Current.Page;
        SideRow Main(string route, string icon, string text) => new(route, icon, text, Selected: page == route, Wide: _wide);
        _nav.Set([new SideLine(Main("", "overview", "Overview")),
            new SideLine(Main("todo", "todo", "To-do") with { Count = risks.Count > 0 ? "" + risks.Count : null, Kind = BadgeKind.Critical, Tip = risks.Count > 0 ? ItemText.Count(risks.Count, "item") + " at risk\nThe only copy of this work is on this computer." : null }),
            new SideLine(Main("chats", "chat", "Chats")), new SideLine(Main("activity", "activity", "Activity")), new SideLine(Main("settings", "settings", "Settings"))]);

        _repos.Set([.. Engine.Repos.Select(r => (r, Risk: per.GetValueOrDefault(r.Config.Id))).OrderByDescending(x => x.Risk > 0).ThenBy(x => x.r.Config.DisplayName, StringComparer.OrdinalIgnoreCase).Select(x =>
        {
            bool bad = x.r.Snapshot.State is not (RepoState.Ok or RepoState.NotScanned);
            var risk = x.Risk > 0 ? ItemText.Count(x.Risk, "item") + " at risk" : null;
            return new SideLine(new("repo/" + x.r.Config.Id, null, x.r.Config.DisplayName, x.Risk > 0 ? "" + x.Risk : null, BadgeKind.Critical, Unreadable: bad, Selected: page == "repo" && Nav.Current.Id == x.r.Config.Id,
                Tip: bad ? "This repository cannot be read. Open it for the reason." + (risk is null ? "" : "\n" + risk + " at the last read") : risk));
        })]);

        var foot = new List<FootLine>();
        var coverage = Ui.Coverage;
        int scans = Engine.ScansRunning;
        if (scans > 0) foot.Add(new FootLine("scan", new("Reading " + ItemText.Count(scans, "repository", "repositories"), null)));
        var syncing = Engine.Agents.Where(a => a is { Syncing: true, Progress: not null }).ToList();
        foreach (var a in syncing) foot.Add(new FootLine(a.Agent, new(AgentIds.DisplayName(a.Agent) + " chats" + (a.Progress is { Total: > 0 } p ? $" {100L * p.Done / p.Total} %" : ""), null, a.Progress!.Stage)));
        if (scans == 0 && coverage.Text is { } gap) foot.Add(new FootLine("gap", new(gap, Ui.Gap is null ? null : "warning", "Not known now\n" + gap)));
        var volumes = Engine.MonitorStatus;
        var tip = volumes.Count == 0 ? null : "Change detection\n" + string.Join("\n", volumes.Select(v => $"{v.Volume} {v.Method}{(v.Problem is null ? "" : ": " + v.Problem)}"));
        if (volumes.Any(v => v.Problem is not null)) foot.Add(new FootLine("monitor", new("Monitoring has a problem", "warning", tip)));
        else if (scans == 0 && syncing.Count == 0 && coverage.Complete) foot.Add(new FootLine("monitor", new(tip is null ? "Not watching for changes" : "Watching for changes", tip is null ? "warning" : "check", tip)));
        _foot.Set([.. foot.Select(l => _wide ? l : new FootLine(l.Key, l.Data with { Wide = false }))]);
    }

    static void OnSide(Line l) => Nav.Go(((SideLine)l).Data.Route);

    // ---------- messages ----------

    int _announced;

    void ReadMessages()
    {
        var all = Ui.Messages;
        _toasts.Set([.. all.Select(m => new ToastLine(m.Id, new(m.Notice.Title, m.Notice.Text, m.Notice.Agent, m.Notice.Route)))]);
        // A screen reader does not find a message that comes without a click.
        foreach (var m in all.Where(m => m.Id > _announced)) SemanticScreenReader.Announce(m.Notice.Title + ". " + m.Notice.Text);
        if (all.Count > 0) _announced = Math.Max(_announced, all[^1].Id);
    }

    static void OnToast(object? sender, EventArgs e)
    {
        if (((BindableObject)sender!).BindingContext is not ToastLine t) return;
        Ui.Dismiss(t.Id);
        if (t.Data.Route.Length > 0) Nav.Go(t.Data.Route);
    }

    static void OnToastClose(object? sender, EventArgs e) { if (((BindableObject)sender!).BindingContext is ToastLine t) Ui.Dismiss(t.Id); }

    // ---------- dialog ----------

    Action? _focusBack;

    void ShowItem()
    {
        bool open = Ui.Item is not null;
        if (open) Dialog.Show(Ui.Item!);
        if (Overlay.IsVisible == open) return;
        Overlay.IsVisible = open;
        if (open) _focusBack = Keys.FocusInside(Overlay);
        else { _focusBack?.Invoke(); _focusBack = null; }
    }

    static void OnOutside(object? sender, TappedEventArgs e) => Ui.CloseItem();
    static void OnEscape() => Ui.CloseItem();
}
