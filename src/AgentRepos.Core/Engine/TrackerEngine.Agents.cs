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

    sealed class AgentEntry(IAgentSource source, EngineTimes times) : IProgress<SyncProgress>
    {
        public readonly IAgentSource Source = source;
        public readonly Lock Gate = new();
        public SyncRequest? Pending;
        /// <summary>What a failed sync did not read. It is asked for again when <see cref="Retry"/> says so.</summary>
        public SyncRequest? Failed;
        public readonly RetryPlan Retry = new(times.RetrySync);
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
            try { a.Probe = a.Source.Probe(); } catch (Exception e) { AppLog.Error("probe " + a.Source.AgentId, e); a.Error = e.Message; }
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
            a.Pending = Join(a.Pending, request);
            if (a.Running) return;
            a.Running = true;
        }
        _ = Task.Run(() => SyncAsync(a));
    }

    static SyncRequest Join(SyncRequest? a, SyncRequest b) =>
        a is null ? b : new(a.Full || b.Full, a.ChangedFolders.Union(b.ChangedFolders).ToList(), a.ChangedFiles.Union(b.ChangedFiles).ToList());

    void RetrySync(AgentEntry a)
    {
        SyncRequest? r;
        lock (a.Gate) { r = a.Failed; a.Failed = null; }
        if (r is not null) RequestSync(a.Source.AgentId, r);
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
                    if (r.Full || !a.Probe.Found)
                    {
                        a.Probe = a.Source.Probe();
                        // The agent was installed while the app runs. Nothing of it was read yet, and its folders are new for the monitor.
                        if (a.Probe.Found && !r.Full) { r = SyncRequest.Everything; _targets.Request(); }
                    }
                    if (a.Probe.Found)
                    {
                        await a.Source.SyncAsync(Index.ForAgent(a.Source.AgentId), r, a, _stop.Token);
                        a.LastSync = DateTimeOffset.UtcNow;
                    }
                    lock (a.Gate)
                    {
                        if (r.Full) a.Failed = null;
                        // The error stays until the files are read that failed.
                        if (a.Failed is null) { a.Error = null; a.Retry.Done(Whole); }
                    }
                    if (!a.Source.PolledFiles.SequenceEqual(a.Polled)) _targets.Request();
                }
                finally { _syncGate.Release(); }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            catch (Exception e)
            {
                AppLog.Error("sync " + a.Source.AgentId, e);
                a.Error = e.Message;
                lock (a.Gate) a.Failed = Join(a.Failed, r);
                a.Retry.Failed(Whole, DateTimeOffset.UtcNow);
            }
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
        try
        {
            // Also a repository that cannot be read now keeps its chats: its folders are known from the last time.
            var roots = _repos.Values.Select(e =>
            {
                lock (e.PublishGate)
                {
                    var s = HasData(e.View.Snapshot) ? e.View.Snapshot : e.Baseline ?? e.View.Snapshot;
                    var keys = s.Worktrees.Select(w => PathNorm.Key(w.Path)).ToHashSet();
                    keys.Add(PathNorm.Key(s.Path));
                    // Conversations in deleted worktrees still belong to the repository.
                    if (e.Memory is not null) keys.UnionWith(e.Memory.Values.Where(m => m.PathKey is not null).Select(m => m.PathKey!));
                    return new RepoRoots(s.RepoId, keys, s.RemoteUrl);
                }
            }).ToList();
            if (all || ids.Count > 2000) Index.MapConversations(roots); else Index.MapConversations(roots, ids);
        }
        catch
        {
            lock (_mapLock) { _changedConversations.UnionWith(ids); _mapAll |= all; }
            _retry.Failed(Map, DateTimeOffset.UtcNow);
            throw;
        }
        _retry.Done(Map);
        // Only new records of agents can change who made what. New folders of a repository were part of its own scan.
        var affected = ids.Count > 2000 ? null : ids.Count == 0 ? new HashSet<string>() : Index.GetReposOf(ids);
        foreach (var e in Active())
            if (affected is null || affected.Contains(e.Config.Id)) Reattribute(e);
        _repoConversations = Index.GetRepoConversationCounts();
        _todoRun.Request();
        RaiseChanged();
        // Nobody needs each step, and a pop-up looks for its agent by itself.
        await Task.Delay(UiVisible && _times.MapPause > TimeSpan.FromSeconds(4) ? TimeSpan.FromSeconds(4) : _times.MapPause, _stop.Token);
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
