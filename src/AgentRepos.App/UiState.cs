using AgentRepos.App.WinUI;
using AgentRepos.Core.Engine;
using AgentRepos.Core.Model;
using AgentRepos.Core.Tracking;

namespace AgentRepos.App;

/// <summary>State of the user interface that must survive when the browser is closed: filters, the open item and messages.</summary>
public sealed class UiState
{
    readonly TrackerEngine _engine;
    readonly System.Threading.Timer _minute;
    readonly Lock _lock = new();
    readonly List<Message> _messages = [];
    int _nextId;

    public sealed record Message(int Id, Notice Notice);
    public sealed record ItemRef(string RepoId, string ItemKey, string? Tab = null);

    /// <summary>Data changed, or a minute passed: texts such as "5 min ago" must be made again.</summary>
    public event Action? Changed;
    public event Action? ItemChanged;

    public ItemRef? Item { get; private set; }
    public bool ShowAllBranches { get; set; }
    public HashSet<string> OpenNodes { get; } = [];
    public string RepoSort { get; set; } = "risk";
    public bool RepoSortDown { get; set; } = true;
    public string RepoFilter { get; set; } = "";
    public bool ShowTools { get; set; }
    public string LastRoute { get; set; } = "";

    public UiState(TrackerEngine engine)
    {
        _engine = engine;
        engine.UiVisible = true;
        engine.Changed += Raise;
        engine.NoticeRaised += OnNotice;
        Desktop.VisibilityChanged += () => { engine.UiVisible = Desktop.IsVisible; if (Desktop.IsVisible) Raise(); };
        _minute = new(_ => { if (Desktop.IsVisible) Raise(); }, null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    void Raise()
    {
        Desktop.SetTrayTip(TrayText());
        if (Desktop.IsVisible) Changed?.Invoke();
    }

    /// <summary>Windows shows at most 127 characters, so the items at risk come first.</summary>
    string TrayText()
    {
        int risk = _engine.Todo.Count(t => t.State == TodoState.Open && t.Urgency == Urgency.AtRisk);
        var unknown = Coverage.Text;
        var text = "AgentRepos: " + (risk > 0 ? ItemText.Count(risk, "item") + " at risk" + (unknown is null ? "" : ". " + unknown) : unknown ?? "nothing needs your attention now");
        return text.Length <= 127 ? text : text[..126] + "…";
    }

    public void Open(string repoId, string itemKey, string? tab = null) { Item = new(repoId, itemKey, tab); ItemChanged?.Invoke(); }
    /// <summary>What is not known now. The engine lists only the monitored repositories.</summary>
    public Coverage Coverage => _engine.Coverage with { Off = _engine.Settings.Current.Repos.Count(r => !r.Monitored) };
    /// <summary>What stays unknown until the user does something. A read or a check that ends by itself is not a part of it.</summary>
    public string? Gap => (Coverage with { Reading = 0, Checking = 0 }).Text;

    public void CloseItem()
    {
        if (Item is null) return;
        Item = null;
        // A new browser goes back to the last page, but not to an item that the user closed.
        if (LastRoute.IndexOf("?item=", StringComparison.Ordinal) is >= 0 and var i) LastRoute = LastRoute[..i];
        ItemChanged?.Invoke();
    }

    public IReadOnlyList<Message> Messages { get { lock (_lock) return [.. _messages]; } }

    void OnNotice(Notice n)
    {
        Say(n);
        // A message in the window is enough while the user works in it.
        if (!Desktop.IsActive) Toasts.Show(n.Title, n.Text, null, n.Route, n.RepoId.Length > 0 ? n.RepoId : "all");
    }

    void Say(Notice n)
    {
        int id = Interlocked.Increment(ref _nextId);
        lock (_lock) { _messages.Add(new(id, n)); if (_messages.Count > 4) _messages.RemoveAt(0); }
        Changed?.Invoke();
        _ = Task.Delay(TimeSpan.FromSeconds(20)).ContinueWith(_ => Dismiss(id), TaskScheduler.Default);
    }

    /// <summary>Opens a folder, or shows a file, in Explorer. The path can be gone since the last scan. Then a message in the window says so.</summary>
    public async Task OpenPathAsync(string path)
    {
        if (await OpenProblemAsync(path) is not { } problem) return;
        lock (_lock) _messages.RemoveAll(m => m.Notice is { Route: "" } n && n.Text == path);
        Say(new("", problem, path, null, "", DateTimeOffset.Now, []));
    }

    /// <summary>Not on the thread of the page: a drive that is not there can need many seconds for an answer.</summary>
    /// <returns>Null when Explorer opens the path, else the reason.</returns>
    public static Task<string?> OpenProblemAsync(string path) => Task.Run(() =>
        Desktop.OpenInExplorer(path) ? null : Path.Exists(path) ? "Explorer cannot open this" : "This does not exist now");

    public void Dismiss(int id)
    {
        lock (_lock) if (_messages.RemoveAll(m => m.Id == id) == 0) return;
        Changed?.Invoke();
    }
}
