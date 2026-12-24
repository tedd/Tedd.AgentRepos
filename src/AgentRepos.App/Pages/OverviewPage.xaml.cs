namespace AgentRepos.App.Pages;

public sealed record TileRow(string Icon, string Title, int Count, string More, string Route, bool Critical = false)
{
    public string Value => Format.Number(Count);
    public string Name => $"{Title}: {Value}. {More}";
}
public sealed class TileLine(string key, TileRow r) : Line<TileRow>(key, r);

/// <param name="IsLast">The last row has the round corners of the table.</param>
/// <param name="OldTip">The last read failed, and these are the numbers from before. Or it was not complete.</param>
/// <param name="GuessedTip">Set when the app guessed the local branch.</param>
public sealed record RepoRow(string Name, string Path, bool IsLast, string? Old, string? OldTip, string Branch, string? GuessedTip, string Branches, string Worktrees, int Files, int Unknown, string DirtyTip, string Open, int UnpushedCount, EqualList<AgentMark> Agents, string Last, string LastTip)
{
    public CornerRadius Corners => new(0, 0, IsLast ? 8 : 0, IsLast ? 8 : 0);
    public bool IsOld => OldTip is not null;
    public bool IsNew => !IsOld;
    public bool IsBranchGuessed => GuessedTip is not null;
    public bool IsBranchSure => !IsBranchGuessed;
    public bool IsDirty => Files > 0 || Unknown > 0;
    public bool IsClean => !IsDirty;
    public string Dirty => Files > 0 ? Format.Number(Files) : "unknown";
    public string DirtyIcon => Unknown > 0 ? "warning" : "file";
    public bool IsUnpushed => UnpushedCount > 0;
    public bool IsPushed => !IsUnpushed;
    public string Unpushed => Format.Number(UnpushedCount);
    public string UnpushedTip => ItemText.Count(UnpushedCount, "branch", "branches") + " with commits that are only on this computer";
    public override string ToString() => $"{Name}, {Branches} branches, {Worktrees} worktrees, {(IsClean ? "no" : Dirty)} uncommitted files, {Open} not merged, {Unpushed} not pushed" + (IsOld ? ", " + Old : "");
}
public sealed class RepoLine(string id, RepoRow r) : Line<RepoRow>(id, r);

/// <param name="Problem">Null while the first read runs.</param>
public sealed record NoDataRow(string Name, string Path, bool IsLast, string? Problem)
{
    public CornerRadius Corners => new(0, 0, IsLast ? 8 : 0, IsLast ? 8 : 0);
    public bool HasProblem => Problem is not null;
    public bool IsReading => !HasProblem;
    public override string ToString() => Name + ", " + (Problem ?? "reading");
}
public sealed class NoDataLine(string id, NoDataRow r) : Line<NoDataRow>(id, r);

/// <summary>All repositories and agents with their numbers. The list has the repositories; all other parts are in its header.</summary>
public partial class OverviewPage : Screen
{
    readonly LineList _tiles = [], _rows = [];
    readonly Dictionary<string, AgentCard> _cards = [];
    List<RepoFacts> _repos = [];
    string _sort = RepoTable.StartOrder;
    bool _down = true;

    public override VisualElement SearchField => Search;

    public OverviewPage()
    {
        InitializeComponent();
        Rows.ItemsSource = _rows;
        BindableLayout.SetItemsSource(Numbers, _tiles);
        Table.SizeChanged += (_, _) => Search.WidthRequest = Math.Clamp(Table.Width - 110, 120, 260);
    }

    public override void Refresh()
    {
        var risks = Engine.Todo.Where(t => t.State == TodoState.Open && t.Urgency == Urgency.AtRisk).CountBy(t => t.RepoId).ToDictionary();
        var tracked = Engine.TrackedAgents;
        _repos = [.. Engine.Repos.Select(v => RepoTable.Read(v, Engine.GetConversationCounts(v.Config.Id), tracked, risks.GetValueOrDefault(v.Config.Id)))];
        ShowTiles();
        ShowAgents();
        ShowRepos();
    }

    void ShowTiles()
    {
        bool none = Engine.Settings.Current.Repos.Count == 0;
        NoRepos.IsVisible = none;
        NoReposTitle.Text = Engine.Settings.LoadProblem is null ? "No repositories yet" : "The list of repositories is empty";
        Numbers.IsVisible = !none;
        var (risk, riskText) = RepoTable.Risk(Engine.Todo, Ui.Coverage.Text, Ui.Gap);
        int dirty = _repos.Sum(r => r.DirtyFolders), unknown = _repos.Sum(r => r.Unknown);
        _tiles.Set([
            new TileLine("tile-risk", new("alert", "At risk", risk, riskText, "todo", true)),
            new TileLine("tile-open", new("branch", "Not merged", _repos.Sum(r => r.Open), "branches with work outside your local branches", "todo?show=notmerged")),
            new TileLine("tile-dirty", new("file", "Uncommitted work", dirty, (dirty == 1 ? "folder" : "folders") + " with " + ItemText.Count(_repos.Sum(r => r.Files), "changed file") + (unknown > 0 ? ", " + ItemText.Count(unknown, "folder") + " cannot be read" : ""), "todo?show=uncommitted")),
            new TileLine("tile-repos", new("repo", "Repositories", _repos.Count, ItemText.Count(_repos.Sum(r => r.Branches), "branch", "branches") + ", " + ItemText.Count(_repos.Sum(r => r.Worktrees), "worktree"), "settings"))]);
    }

    void ShowAgents()
    {
        var agents = Engine.Agents;
        foreach (var a in agents)
        {
            if (!_cards.TryGetValue(a.Agent, out var card)) Agents.Add(_cards[a.Agent] = card = new() { AutomationId = "agent-" + a.Agent });
            card.IsVisible = a.Tracked;
            if (a.Tracked) card.Show(a);
        }
        NoAgents.IsVisible = !agents.Any(a => a.Tracked);
    }

    void ShowRepos()
    {
        var rows = RepoTable.Select(_repos, Search.Text ?? "", _sort, _down);
        Table.IsVisible = _repos.Count > 0;
        Titles.IsVisible = rows.Count > 0;
        NoHit.IsVisible = rows.Count == 0;
        NoHitText.Text = $"No repository has \"{Search.Text}\" in its name or path.";
        Titles.Show(_sort, _down);
        FixedTitles.Show(_sort, _down);
        _rows.Set([.. rows.Select((r, i) => LineOf(r, i == rows.Count - 1))]);
    }

    static Line LineOf(RepoFacts r, bool last)
    {
        var (c, s) = (r.View.Config, r.View.Snapshot);
        if (!Format.HasData(s)) return new NoDataLine(c.Id, new(c.DisplayName, s.Path, last, s.State == RepoState.NotScanned ? null : RepoTable.StateText(s)));
        var guess = s.LocalBranchGuessed ? s.LocalBranches.FirstOrDefault() : null;
        return new RepoLine(c.Id, new(c.DisplayName, s.Path, last,
            s.State == RepoState.Error ? "last read failed" : s.Error is null ? null : "last read not complete", s.State == RepoState.Error ? "The last read failed. You see the state from before.\n" + s.Error : s.Error,
            s.LocalBranches.FirstOrDefault() ?? "none", guess is null ? null : Format.Guessed(guess, c.LocalBranches), Format.Number(r.Branches), Format.Number(r.Worktrees), r.Files, r.Unknown, r.DirtyTip,
            Format.Number(r.Open), r.Unpushed, r.Agents, r.Last is null ? "" : Format.Ago(r.Last), Format.Date(r.Last)));
    }

    // ---------- actions ----------

    void OnRefresh(object? sender, EventArgs e) => Engine.RefreshAll();
    void OnSettings(object? sender, EventArgs e) => Nav.Go("settings");
    void OnAgentSettings(object? sender, EventArgs e) => Nav.Go("settings?part=app");
    void OnTile(object? sender, EventArgs e) => Nav.Go(((TileLine)((BindableObject)sender!).BindingContext).Data.Route);
    void OnLine(Line l) => Nav.Go("repo/" + l.Key);
    void OnSearch(object? sender, TextChangedEventArgs e) => ShowRepos();
    void OnClear(object? sender, EventArgs e)
    {
        // First the focus, because the button goes away with the text.
        Search.Focus();
        Search.Text = "";
    }

    void OnTitle(string key)
    {
        (_sort, _down) = RepoTable.Click(key, _sort, _down);
        ShowRepos();
    }

    void OnScrolled(object? sender, ItemsViewScrolledEventArgs e) => FixedTitles.IsVisible = Titles.IsVisible && e.VerticalOffset > Table.Y + Titles.Y;
}
