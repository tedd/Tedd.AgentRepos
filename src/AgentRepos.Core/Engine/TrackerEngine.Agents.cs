using System.Collections.Concurrent;
using AgentRepos.Core.Agents;
using AgentRepos.Core.Model;
using AgentRepos.Core.Storage;

namespace AgentRepos.Core.Engine;

public sealed partial class TrackerEngine
{
    readonly ConcurrentDictionary<string, AgentEntry> _agents = new();
    readonly SemaphoreSlim _syncGate = new(2);
    readonly Coalescer _map, _totals;
    readonly Lock _mapLock = new();
    HashSet<long> _changedConversations = [];
    bool _mapAll;
    volatile IReadOnlyList<LiveSession> _live = [];
    volatile IReadOnlyDictionary<string, AgentTotals> _agentTotals = new Dictionary<string, AgentTotals>();
    volatile IReadOnlyDictionary<string, IReadOnlyDictionary<string, (int Count, DateTimeOffset? Last)>> _repoConversations = new Dictionary<string, IReadOnlyDictionary<string, (int, DateTimeOffset?)>>();
    bool _uiVisible;

    sealed class AgentEntry(IAgentSource source) : IProgress<SyncProgress>
    {
        public readonly IAgentSource Source = source;
        public readonly Lock Gate = new();
        public SyncRequest? Pending;
        public volatile bool Running;
        public volatile SyncProgress? Progress;
        public volatile string? Error;
        public AgentProbe Probe = new(false, "");
        public DateTimeOffset? LastSync;
        /// <summary>What the monitor polls now. A new conversation can bring a new database file.</summary>
        public IReadOnlyList<string> Polled = [];
        public Action? Changed;
        void IProgress<SyncProgress>.Report(SyncProgress p) { Progress = p; Changed?.Invoke(); }
    }

    /// <summary>Set by the window. Live sessions are read often only while somebody can see them.</summary>
    public bool UiVisible
    {
        get => _uiVisible;
        set { if (_uiVisible == value) return; _uiVisible = value; if (value && _started) { _totals.Request(); _ = Task.Run(ReadLiveSessions); } }
    }

    public IReadOnlyList<LiveSession> Live => _live;

    /// <summary>All agents that the app can read, in display order.</summary>
    public IReadOnlyList<AgentStatus> Agents => AgentIds.Trackable.Where(_agents.ContainsKey).Select(id =>
    {
        var a = _agents[id];
        return new AgentStatus(id, Settings.Current.IsTracked(id), a.Probe, _agentTotals.GetValueOrDefault(id), _live.Where(l => l.Agent == id).ToList(), a.Running, a.Running ? a.Progress : null, a.Error, a.LastSync);
    }).ToList();

    /// <summary>Agent to number of conversations for one repository.</summary>
    public IReadOnlyDictionary<string, (int Count, DateTimeOffset? Last)> GetConversationCounts(string repoId) =>
        _repoConversations.GetValueOrDefault(repoId) ?? new Dictionary<string, (int, DateTimeOffset?)>();

    /// <summary>The agents that Settings has switched on, as a filter for conversations.</summary>
    public IReadOnlyCollection<string> TrackedAgents => _agents.Keys.Where(Settings.Current.IsTracked).ToList();

    void StartAgents()
    {
        foreach (var a in _agents.Values)
        {
            a.Changed = RaiseChanged;
            a.Probe = a.Source.Probe();
            if (Settings.Current.IsTracked(a.Source.AgentId)) RequestSync(a.Source.AgentId, SyncRequest.Everything);
        }
        _totals.Request();
        RequestMapAll();
    }

    void RequestSync(string agent, SyncRequest request)
    {
        if (!_agents.TryGetValue(agent, out var a) || !Settings.Current.IsTracked(agent) || _stop.IsCancellationRequested) return;
        lock (a.Gate)
        {
            a.Pending = a.Pending is null ? request
                : new(a.Pending.Full || request.Full, a.Pending.ChangedFolders.Union(request.ChangedFolders).ToList(), a.Pending.ChangedFiles.Union(request.ChangedFiles).ToList());
            if (a.Running) return;
            a.Running = true;
        }
        _ = Task.Run(() => SyncAsync(a));
    }

    async Task SyncAsync(AgentEntry a)
    {
        while (true)
        {
            SyncRequest r;
            lock (a.Gate)
            {
                if (a.Pending is null || _stop.IsCancellationRequested) { a.Running = false; a.Progress = null; break; }
                r = a.Pending; a.Pending = null;
            }
            try
            {
                await _syncGate.WaitAsync(_stop.Token);
                try
                {
                    RaiseChanged();
                    if (r.Full) a.Probe = a.Source.Probe();
                    if (a.Probe.Found) await a.Source.SyncAsync(Index.ForAgent(a.Source.AgentId), r, a, _stop.Token);
                    a.Error = null;
                    a.LastSync = DateTimeOffset.UtcNow;
                    if (!a.Source.PolledFiles.SequenceEqual(a.Polled)) _targets.Request();
                }
                finally { _syncGate.Release(); }
            }
            catch (OperationCanceledException) { }
            catch (Exception e) { AppLog.Error("sync " + a.Source.AgentId, e); a.Error = e.Message; }
        }
        _totals.Request();
        RaiseChanged();
    }

    // ---------- conversations to repositories ----------

    void OnConversationsChanged(IReadOnlyCollection<long> ids)
    {
        lock (_mapLock) _changedConversations.UnionWith(ids);
        _map.Request();
        _totals.Request();
    }

    void RequestMapAll() { lock (_mapLock) _mapAll = true; if (_started) _map.Request(); }

    async Task MapAsync()
    {
        HashSet<long> ids; bool all;
        lock (_mapLock) { ids = _changedConversations; _changedConversations = []; all = _mapAll; _mapAll = false; }
        if (!all && ids.Count == 0) return;
        var roots = _repos.Values.Where(e => e.View.Snapshot.State == RepoState.Ok).Select(e =>
        {
            var s = e.View.Snapshot;
            var keys = s.Worktrees.Select(w => PathNorm.Key(w.Path)).ToHashSet();
            keys.Add(PathNorm.Key(s.Path));
            // Conversations in deleted worktrees still belong to the repository.
            lock (e.PublishGate) if (e.Memory is not null) keys.UnionWith(e.Memory.Values.Where(m => m.PathKey is not null).Select(m => m.PathKey!));
            return new RepoRoots(s.RepoId, keys, s.RemoteUrl);
        }).ToList();
        if (all || ids.Count > 2000) Index.MapConversations(roots); else Index.MapConversations(roots, ids);
        var affected = all || ids.Count > 2000 ? null : Index.GetReposOf(ids);
        foreach (var e in Active())
            if (affected is null || affected.Contains(e.Config.Id)) Reattribute(e);
        _repoConversations = Index.GetRepoConversationCounts();
        _todoRun.Request();
        RaiseChanged();
        // Agents that work write all the time. Nobody needs each step, and a pop-up looks for its agent by itself.
        await Task.Delay(TimeSpan.FromSeconds(UiVisible ? 4 : 20), _stop.Token);
    }

    async Task ReadTotalsAsync()
    {
        // Nobody sees the numbers while the window is closed. They are read again when it opens.
        if (!UiVisible && _agentTotals.Count > 0) return;
        _agentTotals = Index.GetAgentTotals(DateTimeOffset.UtcNow).ToDictionary(t => t.Agent);
        RaiseChanged();
        await Task.Delay(TimeSpan.FromSeconds(2), _stop.Token);
    }

    void ReadLiveSessions()
    {
        var l = new List<LiveSession>();
        foreach (var a in _agents.Values)
            if (Settings.Current.IsTracked(a.Source.AgentId))
                try { l.AddRange(a.Source.GetLiveSessions()); } catch (Exception e) { AppLog.Warn("live " + a.Source.AgentId, e.Message); }
        bool same = l.Count == _live.Count && l.Zip(_live).All(p => p.First.SourceId == p.Second.SourceId && p.First.Busy == p.Second.Busy && p.First.Folder == p.Second.Folder && p.First.Title == p.Second.Title);
        _live = l;
        if (!same) { _todoRun.Request(); RaiseChanged(); }
    }
}
