namespace AgentRepos.App.Pages;

public sealed class RepoSetLine(RepoSetRow r) : Line<RepoSetRow>(r.Id, r)
{
    /// <summary>The branches that the field can offer.</summary>
    public Func<IReadOnlyList<string>> Names { get; } = () => BranchNames.Of(MauiProgram.Engine!.GetRepo(r.Id)?.Snapshot);
}

public sealed record FoundRow(int Count, int Picked)
{
    public string Title => "Agents also worked in " + ItemText.Count(Count, "other repository", "other repositories");
    public string Add => Picked == 0 ? "Add selected" : "Add " + Picked;
    public bool Any => Picked > 0;
    public override string ToString() => Title;
}
/// <summary>The title above the repositories that the chats of the agents name.</summary>
public sealed class FoundLine(FoundRow r) : Line<FoundRow>("found", r);

public sealed record PickAllRow(bool? State) { public override string ToString() => "Select all"; }
public sealed class PickAllLine(int picked, int count) : Line<PickAllRow>("all", new(picked == count ? true : picked == 0 ? false : null));

public sealed record PickRow(string Path, bool Picked, string Detail, IReadOnlyList<string> Agents) 
{
    public string Tip => Detail.Length == 0 ? Path : Path + "\n" + Detail;
    public override string ToString() => Path;
}
/// <summary>A folder to choose.</summary>
public sealed class PickLine(PickRow r) : Line<PickRow>("pick:" + r.Path, r);

/// <summary>The list of repositories: which ones the app monitors, their local branches, and three ways to add more.</summary>
public partial class RepoSettings : ContentView
{
    /// <summary>With more repositories the list has a search field, and a button that goes to the suggestions below it.</summary>
    const int Many = 12;
    /// <summary>The other columns and the spaces take 254 of the width.</summary>
    const double NarrowWidth = Halves.Narrow + 254;

    static TrackerEngine Engine => MauiProgram.Engine!;
    static AppSettings S => Engine.Settings.Current;

    readonly LineList _lines = [], _findLines = [];
    IReadOnlyList<RepoConfig> _shown = [];
    IReadOnlyList<RepoSuggestion> _suggestions = [];
    /// <summary>Selected folders: of the suggestions, and of the last search.</summary>
    readonly HashSet<string> _picked = [], _foundPick = [];
    IReadOnlyList<string> _found = [];
    CancellationTokenSource? _find;
    int _chats = -1, _repoCount = -1;

    public RepoSettings()
    {
        InitializeComponent();
        Rows.ItemsSource = _lines;
        FindRows.ItemsSource = _findLines;
        Loaded += (_, _) => Keys.Attach(FindPart, EndFind, () => { }, MauiProgram.Ui!.Back);
    }

    public VisualElement? SearchField => Filter.IsVisible ? Filter : null;

    /// <summary>The user can have made a repository in one of the folders since the last time.</summary>
    public void Open() => _repoCount = -1;

    public void Leave()
    {
        CloseFind();
        Say(null);
    }

    public void Refresh()
    {
        var filter = Filter.Text ?? "";
        _shown = [.. S.Repos.Where(r => r.Path.Contains(filter, StringComparison.OrdinalIgnoreCase) || r.DisplayName.Contains(filter, StringComparison.OrdinalIgnoreCase)).OrderBy(r => r.DisplayName, StringComparer.OrdinalIgnoreCase)];
        var next = new List<Line>(_shown.Select(r => new RepoSetLine(RepoSetRow.Of(r, Engine.GetRepo(r.Id)?.Snapshot))));
        if (S.Repos.Count == 0) next.Add(new EmptyLine("The list is empty", "Add a folder with a git repository, or let AgentRepos find the repositories in a folder such as your source folder."));
        else if (_shown.Count == 0) next.Add(new EmptyLine("Not found", $"No repository has \"{filter}\" in its name or path."));
        if (_suggestions.Count > 0)
        {
            next.Add(new FoundLine(new(_suggestions.Count, _picked.Count)));
            next.Add(new PickAllLine(_picked.Count, _suggestions.Count));
            next.AddRange(_suggestions.Select(s => new PickLine(new(s.Path, _picked.Contains(s.Path), ItemText.Count(s.Conversations, "chat") + ", " + Format.Ago(s.LastActive), s.Agents))));
        }
        _lines.Set(next);

        Filter.IsVisible = S.Repos.Count > Many || filter.Length > 0;
        Elsewhere.IsVisible = S.Repos.Count > Many && _suggestions.Count > 0;
        ToFound.Text = "Show " + ItemText.Count(_suggestions.Count, "repository", "repositories") + " from your chats";
        Head.IsVisible = S.Repos.Count > 0;
        int on = _shown.Count(r => r.Monitored);
        MonitorAll.IsChecked = on == 0 ? false : on == _shown.Count ? true : null;
        MonitorAll.IsEnabled = _shown.Count > 0;
        var which = filter.Length == 0 ? "Monitor all" : "Monitor the " + ItemText.Count(_shown.Count, "repository", "repositories") + " below";
        ToolTipProperties.SetText(MonitorAll, which + "\nSwitch " + (filter.Length == 0 ? "all" : "only these") + " on or off");
        SemanticProperties.SetDescription(MonitorAll, which);

        // The first read of the chats finds more folders.
        int chats = Engine.Agents.Sum(a => a.Totals?.Conversations ?? 0);
        if ((chats, S.Repos.Count) != (_chats, _repoCount)) { (_chats, _repoCount) = (chats, S.Repos.Count); ReadSuggestions(); }
    }

    /// <summary>In a narrow window the search field has its own row, and the fields for the branches are below the names.</summary>
    protected override void OnSizeAllocated(double width, double height)
    {
        base.OnSizeAllocated(width, height);
        if (width <= 0) return;
        bool narrow = width < NarrowWidth;
        Grid.SetRow(Filter, narrow ? 1 : 0);
        Grid.SetColumn(Filter, narrow ? 0 : 2);
        Grid.SetColumnSpan(Filter, narrow ? 3 : 1);
        Filter.WidthRequest = narrow ? -1 : 220;
        Filter.HorizontalOptions = narrow ? LayoutOptions.Fill : LayoutOptions.End;
        Filter.Margin = narrow ? new(0, 8, 0, 0) : default;
        BranchHead.IsVisible = !narrow;
        RepoHead.Text = narrow ? "Repository, local branches" : "Repository";
    }

    async void ReadSuggestions()
    {
        var of = (_chats, _repoCount);
        var next = await Engine.GetSuggestionsAsync();
        if (of != (_chats, _repoCount)) return; // a later read has begun
        _suggestions = next;
        _picked.IntersectWith(next.Select(s => s.Path));
        Refresh();
    }

    async Task ChangeAsync(Action change)
    {
        await SettingsPage.ChangeAsync(change);
        Refresh();
    }

    // ---------- one repository ----------

    static RepoSetRow RowOf(object? sender) => ((RepoSetLine)((BindableObject)sender!).BindingContext).Data;

    async void OnMonitor(object? sender, bool on) { var id = RowOf(sender).Id; await ChangeAsync(() => Engine.UpdateRepo(id, r => r with { Monitored = on })); }

    async void OnMonitorAll(object? sender, bool on)
    {
        var ids = _shown.Select(r => r.Id).ToHashSet();
        int before = _shown.Count(r => r.Monitored);
        // The next click cannot bring a selection back.
        if (before > 0 && before < ids.Count && !await Window!.Page!.DisplayAlertAsync("Monitor all " + ids.Count + "?", ItemText.Count(ids.Count - before, "repository", "repositories") + " that you switched off will be on again.", "Monitor all", "Cancel")) { Refresh(); return; }
        await ChangeAsync(() => Engine.Settings.Update(s => s with { Repos = [.. s.Repos.Select(r => r.Monitored == on || !ids.Contains(r.Id) ? r : r with { Monitored = on })] }));
    }

    async void OnBranches(object? sender, string text) { var id = RowOf(sender).Id; await ChangeAsync(() => Engine.UpdateRepo(id, r => r with { LocalBranches = [.. BranchNames.Parse(text)] })); }

    static void OnOpenRepo(object? sender, EventArgs e) => Nav.Go("repo/" + RowOf(sender).Id);

    async void OnRemove(object? sender, EventArgs e)
    {
        var row = RowOf(sender);
        if (!await Window!.Page!.DisplayAlertAsync("Remove " + row.Name + " from the list?", "The files stay. AgentRepos deletes what it stored about this repository: items marked as done or snoozed, the activity and the local branches. To stop only the watching, switch off Monitor.", "Remove", "Cancel")) return;
        // The row with the focus goes away, so the focus goes to the same button of another row first.
        Keys.ToNextRow(Rows);
        await ChangeAsync(() => Engine.RemoveRepo(row.Id));
    }

    void OnFilter(object? sender, TextChangedEventArgs e)
    {
        Refresh();
        Rows.ScrollToTop();
    }

    // ---------- add ----------

    void Say(string? text)
    {
        Message.Text = text;
        Message.IsVisible = text is not null;
        if (text is not null) SemanticScreenReader.Announce(text);
    }

    async Task AddAsync(IReadOnlyList<string> paths)
    {
        var r = await Engine.AddReposAsync(paths);
        var parts = new List<string>();
        if (r.Added > 0) parts.Add(ItemText.Count(r.Added, "repository", "repositories") + " added.");
        else if (r.Problems.Count == 0) parts.Add(r.Known == 1 ? "It is in the list already." : "They are in the list already.");
        if (r.Problems.Count > 0) parts.Add(r.Problems[0]);
        if (r.Problems.Count > 1) parts.Add(ItemText.Count(r.Problems.Count - 1, "more folder", "more folders") + " cannot be added.");
        Say(string.Join(" ", parts));
        Refresh();
    }

    async void OnAdd(object? sender, EventArgs e) { if (await Desktop.PickFolderAsync() is { } p) await AddAsync([p]); }

    void OnToFound(object? sender, EventArgs e) => Rows.ShowLine(_lines.TakeWhile(l => l is not FoundLine).Count(), ScrollToPosition.Start);

    async void OnAddPicked(object? sender, EventArgs e)
    {
        string[] paths = [.. _picked];
        _picked.Clear();
        // The button is not enabled any more, so it cannot keep the focus.
        AddButton.Focus();
        await AddAsync(paths);
    }

    /// <summary>The two lists to choose from have the same rows.</summary>
    void OnPick(object? sender, bool on)
    {
        var path = ((PickLine)((BindableObject)sender!).BindingContext).Data.Path;
        var set = FindPart.IsVisible ? _foundPick : _picked;
        if (on) set.Add(path); else set.Remove(path);
        ShowPicks();
    }

    void OnPickAll(object? sender, bool on)
    {
        var (set, all) = FindPart.IsVisible ? (_foundPick, _found) : (_picked, _suggestions.Select(s => s.Path));
        set.Clear();
        if (on) set.UnionWith(all);
        ShowPicks();
    }

    void ShowPicks() { if (FindPart.IsVisible) ShowFind(); else Refresh(); }

    // ---------- find in a folder ----------

    async void OnFind(object? sender, EventArgs e) { if (await Desktop.PickFolderAsync() is { } p) await FindAsync(p); }

    async Task FindAsync(string root)
    {
        CloseFind();
        // The user can cancel and search again before the first search ends. Only the last one has a result.
        var mine = _find = new();
        FindTitle.Text = "Repositories in " + root;
        ToolTipProperties.SetText(FindTitle, root);
        ListPart.IsVisible = false;
        FindPart.IsVisible = true;
        ShowFind();
        CancelFind.Focus();
        IReadOnlyList<string> found = [];
        try
        {
            var known = S.Repos.Select(r => PathNorm.Key(r.Path)).ToHashSet();
            found = await Task.Run(async () => (await Engine.FindRepositoriesAsync(root, mine.Token)).Where(p => !known.Contains(PathNorm.Key(p))).Order(StringComparer.OrdinalIgnoreCase).ToList());
        }
        catch (OperationCanceledException) { }
        if (mine != _find) return;
        _find = null;
        _found = found;
        _foundPick.UnionWith(found);
        ShowFind();
        SemanticScreenReader.Announce(FindState.Text);
    }

    void ShowFind()
    {
        Finding.IsVisible = Finding.IsRunning = _find is not null;
        FindState.Text = _find is not null ? "Looking for repositories" : _found.Count == 0 ? "No repository was found, or all are in the list already." : ItemText.Count(_found.Count, "repository", "repositories") + " not in the list yet";
        _findLines.Set(_found.Count == 0 ? [] : [new PickAllLine(_foundPick.Count, _found.Count), .. _found.Select(p => new PickLine(new(p, _foundPick.Contains(p), "", [])))]);
        AddFound.Text = _foundPick.Count == 0 ? "Add" : "Add " + _foundPick.Count;
        AddFound.IsEnabled = _foundPick.Count > 0;
    }

    void OnCancelFind(object? sender, EventArgs e) => EndFind();

    void EndFind() { CloseFind(); FindButton.Focus(); }

    void CloseFind()
    {
        _find?.Cancel();
        _find = null;
        _found = [];
        _foundPick.Clear();
        Finding.IsRunning = FindPart.IsVisible = false;
        ListPart.IsVisible = true;
    }

    async void OnAddFound(object? sender, EventArgs e)
    {
        string[] paths = [.. _foundPick];
        EndFind();
        await AddAsync(paths);
    }
}
