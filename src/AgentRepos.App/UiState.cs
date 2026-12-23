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
        int risk = _engine.Todo.Count(t => t.State == TodoState.Open && t.Urgency == Urgency.AtRisk);
        Desktop.SetTrayTip(risk == 0 ? "AgentRepos: nothing at risk" : "AgentRepos: " + ItemText.Count(risk, "item") + " at risk");
        if (Desktop.IsVisible) Changed?.Invoke();
    }

    public void Open(string repoId, string itemKey, string? tab = null) { Item = new(repoId, itemKey, tab); ItemChanged?.Invoke(); }
    public void CloseItem() { if (Item is null) return; Item = null; ItemChanged?.Invoke(); }

    public IReadOnlyList<Message> Messages { get { lock (_lock) return [.. _messages]; } }

    void OnNotice(Notice n)
    {
        int id = Interlocked.Increment(ref _nextId);
        lock (_lock) { _messages.Add(new(id, n)); if (_messages.Count > 4) _messages.RemoveAt(0); }
        Changed?.Invoke();
        // A message in the window is enough while the user works in it.
        if (!Desktop.IsActive) Toasts.Show(n.Title, n.Text, null, n.Route, n.RepoId.Length > 0 ? n.RepoId : "all");
        _ = Task.Delay(TimeSpan.FromSeconds(20)).ContinueWith(_ => Dismiss(id), TaskScheduler.Default);
    }

    public void Dismiss(int id)
    {
        lock (_lock) if (_messages.RemoveAll(m => m.Id == id) == 0) return;
        Changed?.Invoke();
    }
}
