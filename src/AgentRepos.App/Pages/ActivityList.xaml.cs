namespace AgentRepos.App.Pages;

public sealed record ActivityRow(string Time, string? Agent, ClaimLevel Level, string AgentTip, string Icon, string Text, string Repo, string Route) {
    /// <summary>The list of one repository has no name in its rows.</summary>
    public GridLength RepoWidth => Repo.Length > 0 ? 180 : 0;
    public override string ToString() => string.Join(", ", new[] { Time, Text, Repo, AgentTip }.Where(t => t.Length > 0));
}
public sealed class ActivityLine(string key, ActivityRow r) : Line<ActivityRow>(key, r);

/// <summary>What happened, by day: for all repositories, or for one.</summary>
public partial class ActivityList : ContentView
{
    const int Page = 100;
    static TrackerEngine Engine => MauiProgram.Engine!;

    readonly LineList _lines = [];
    string? _repoId;
    int _count = Page, _read;
    bool _open, _more;

    public ActivityList()
    {
        InitializeComponent();
        Rows.ItemsSource = _lines;
        Engine.ActivityChanged += () => Dispatcher.Later(Refresh);
    }

    /// <param name="repoId">Null for all repositories.</param>
    public void Open(string? repoId)
    {
        if (repoId != _repoId) { _repoId = repoId; _count = Page; _lines.Clear(); }
        _open = true;
        Refresh();
    }

    public void Close() => _open = false;

    public async void Refresh()
    {
        if (!_open || !Desktop.IsVisible) return;
        int read = ++_read, n = _count;
        var repo = _repoId;
        var events = await Task.Run(() => Engine.Index.GetActivity(repo, n + 1));
        if (read != _read) return; // a later read has begun
        var next = new List<Line>();
        foreach (var day in events.Take(n).GroupBy(x => Format.Day(x.At)))
        {
            next.Add(new HeadingLine(day.Key));
            next.AddRange(day.Select(e => new ActivityLine("" + e.Id, new(Format.Time(e.At), e.Agent, e.AgentLevel,
                e.Agent is null ? "No agent record found" : (e.AgentLevel == ClaimLevel.Certain ? "" : "Probably ") + AgentIds.DisplayName(e.Agent), IconOf(e.Kind),
                EventText.Describe(e) + (e.Detail is not null && e.Kind is not (ActivityKind.BranchUpdated or ActivityKind.BranchRenamed) ? " · " + e.Detail : ""),
                repo is null ? Engine.GetRepo(e.RepoId)?.Config.DisplayName ?? "" : "", EventText.RouteOf(e.RepoId, e.ItemKey)))));
        }
        if (next.Count == 0) next.Add(new EmptyLine("No activity yet", "New branches and worktrees, new commits and uncommitted work appear here when they happen."));
        if (events.Count > n) next.Add(new MoreLine("Show older entries"));
        _lines.Set(next, _more);
        _more = false;
    }

    void OnLine(Line l)
    {
        if (l is ActivityLine a) Nav.Go(a.Data.Route);
        if (l is MoreLine) { _count += Page; _more = true; Refresh(); }
    }

    static string IconOf(ActivityKind k) => k switch
    {
        ActivityKind.WorktreeCreated or ActivityKind.WorktreeRemoved => "worktree", ActivityKind.WorktreeDirty or ActivityKind.WorktreeClean => "file", ActivityKind.BranchUpdated or ActivityKind.WorktreeUpdated => "commit",
        ActivityKind.BranchMerged => "merge", ActivityKind.BranchPushed => "push", ActivityKind.BranchDeleted => "trash", _ => "branch"
    };
}
