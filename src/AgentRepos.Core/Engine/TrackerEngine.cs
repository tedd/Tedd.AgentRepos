using System.Collections.Concurrent;
using System.Text.Json;
using AgentRepos.Core.Agents;
using AgentRepos.Core.Git;
using AgentRepos.Core.Model;
using AgentRepos.Core.Monitoring;
using AgentRepos.Core.Storage;
using AgentRepos.Core.Tracking;

namespace AgentRepos.Core.Engine;

/// <summary>
/// Connects everything: the change monitor starts small git scans and agent syncs, their results go through the attribution
/// into the to-do list, the activity list and the notices. The user interface only reads the published state and listens to
/// <see cref="Changed"/>. All public members are thread safe; the published objects are immutable.
/// </summary>
public sealed partial class TrackerEngine : IAsyncDisposable
{
    /// <summary>Change it when an update must read all repositories again.</summary>
    const int CacheVersion = 2;
    // Only nulls are left out. "false" must be written, because some properties are true when they are missing.
    static readonly JsonSerializerOptions Json = new() { IgnoreReadOnlyProperties = true, DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    readonly IRepoReader _git;
    readonly IChangeMonitor _monitor;
    readonly IAttributor _attributor;
    readonly CancellationTokenSource _stop = new();
    readonly ConcurrentDictionary<string, RepoEntry> _repos = new();
    readonly SemaphoreSlim _scanGate = new(3), _resolveGate = new(1);
    readonly Coalescer _raise, _targets, _todoRun;
    readonly Lock _settingsLock = new();
    Task? _housekeeping;
    volatile IReadOnlyList<TodoItem> _todo = [];
    volatile IReadOnlyList<OrphanFolder> _orphans = [];
    volatile bool _started;

    public SettingsStore Settings { get; }
    public IndexStore Index { get; }

    /// <summary>Something that the user interface shows has changed. Joined: at most some times per second.</summary>
    public event Action? Changed;
    /// <summary>Changes that the user must hear about, already filtered by the notification settings.</summary>
    public event Action<Notice>? NoticeRaised;

    sealed class RepoEntry(RepoConfig config, RepoView view)
    {
        public readonly Lock Gate = new();
        /// <summary>Held while a new view is made, so that two results are never mixed.</summary>
        public readonly Lock PublishGate = new();
        public volatile RepoConfig Config = config;
        public volatile RepoView View = view;
        public RefreshScope? Pending;
        public bool Running, Resolving, Dirty;
        /// <summary>The view comes from the last run of the app. The first scan then shows what changed in the meantime.</summary>
        public bool FromCache;
        /// <summary>The next scan is compared with this. See <see cref="SnapshotDiffer.NextBaseline"/>.</summary>
        public RepoSnapshot? Baseline;
        public volatile IReadOnlyList<CommitInfo>? Open;
        public Dictionary<string, RefMemory>? Memory;
        public IReadOnlyList<string>? TrackedNoise;
        public DateTimeOffset LastFull;
    }

    sealed record CachedRepo(int Version, RepoSnapshot Snapshot, Dictionary<string, ItemAttribution> Attribution);

    public TrackerEngine(SettingsStore settings, IndexStore index, IRepoReader git, IChangeMonitor monitor, IAttributor attributor, IReadOnlyList<IAgentSource> sources)
    {
        Settings = settings; Index = index; _git = git; _monitor = monitor; _attributor = attributor;
        _raise = new("ui", TimeSpan.FromMilliseconds(120), () => { Changed?.Invoke(); return Task.CompletedTask; }, _stop.Token);
        _targets = new("monitor", TimeSpan.FromMilliseconds(400), UpdateTargetsAsync, _stop.Token);
        _todoRun = new("todo", TimeSpan.FromMilliseconds(250), () => { BuildTodo(); return Task.CompletedTask; }, _stop.Token);
        _map = new("map", TimeSpan.FromSeconds(1.5), MapAsync, _stop.Token);
        _totals = new("totals", TimeSpan.FromSeconds(1), ReadTotalsAsync, _stop.Token);
        _notices = new("notices", NoticeDelay, SendNoticesAsync, _stop.Token);
        foreach (var s in sources) _agents[s.AgentId] = new(s);
        LoadCache();
    }

    // ---------- published state ----------

    /// <summary>The monitored repositories in the order of the settings.</summary>
    public IReadOnlyList<RepoView> Repos => Settings.Current.Repos.Where(r => r.Monitored).Select(r => _repos.GetValueOrDefault(r.Id)?.View).OfType<RepoView>().ToList();
    public RepoView? GetRepo(string id) => _repos.GetValueOrDefault(id)?.View;
    public bool IsScanning(string id) => _repos.TryGetValue(id, out var e) && (e.Running || e.Resolving);
    /// <summary>Repositories that wait for a scan or are scanned now.</summary>
    public int ScansRunning => _repos.Values.Count(e => e.Running);
    public IReadOnlyList<CommitInfo>? GetOpenCommits(string id) => _repos.GetValueOrDefault(id)?.Open;
    /// <summary>All items: open, snoozed and done.</summary>
    public IReadOnlyList<TodoItem> Todo => _todo;
    public IReadOnlyList<VolumeStatus> MonitorStatus => _monitor.Status;

    void RaiseChanged() => _raise.Request();

    // ---------- start and stop ----------

    void LoadCache()
    {
        var saved = Index.LoadSnapshots();
        foreach (var r in Settings.Current.Repos)
        {
            var e = new RepoEntry(r, Empty(r));
            if (saved.TryGetValue(r.Id, out var json))
                try
                {
                    if (JsonSerializer.Deserialize<CachedRepo>(json, Json) is { Version: CacheVersion } c)
                    {
                        e.View = new(r, c.Snapshot, c.Attribution);
                        e.FromCache = true;
                        e.LastFull = c.Snapshot.ScannedAt;
                    }
                }
                catch (JsonException) { }
            _repos[r.Id] = e;
        }
        BuildTodo();
    }

    static RepoView Empty(RepoConfig r) => new(r, new RepoSnapshot { RepoId = r.Id, Path = r.Path }, new Dictionary<string, ItemAttribution>());

    /// <summary>Starts the monitor, the first scans and the agent syncs. Returns at once.</summary>
    public void Start()
    {
        if (_started) return;
        _started = true;
        Settings.Changed += OnSettingsChanged;
        Index.ConversationsChanged += OnConversationsChanged;
        _monitor.RepoChanged += c => { if (_repos.TryGetValue(c.RepoId, out var e)) Enqueue(e, c.Scope); };
        _monitor.AgentChanged += c => RequestSync(c.AgentId, new(c.Full, c.Folders, c.Files));
        _housekeeping = Task.Run(async () =>
        {
            // The branch and worktree lists are cheap. Uncommitted work comes from the journal, or from the first full scan.
            foreach (var e in Active()) Enqueue(e, e.FromCache ? new RefreshScope(RefreshParts.Refs | RefreshParts.Worktrees | RefreshParts.Stashes) : RefreshScope.Everything);
            await UpdateTargetsAsync();
            StartAgents();
            await HousekeepingAsync();
        });
    }

    public async ValueTask DisposeAsync()
    {
        if (_stop.IsCancellationRequested) return;
        Settings.Changed -= OnSettingsChanged;
        Index.ConversationsChanged -= OnConversationsChanged;
        SaveState(force: true);
        await _stop.CancelAsync();
        try { await _monitor.DisposeAsync(); } catch (Exception e) { AppLog.Error("stop", e); }
        if (_housekeeping is not null) try { await _housekeeping.WaitAsync(TimeSpan.FromSeconds(3)); } catch (Exception e) when (e is TimeoutException or OperationCanceledException) { }
        // Syncs stop between two batches. The index refuses writes after this, and the cursors are saved with the data.
        for (int i = 0; i < 40 && _agents.Values.Any(a => a.Running); i++) await Task.Delay(50);
        Index.Dispose();
    }

    IEnumerable<RepoEntry> Active() => Settings.Current.Repos.Where(r => r.Monitored).Select(r => _repos.GetValueOrDefault(r.Id)).OfType<RepoEntry>();

    async Task HousekeepingAsync()
    {
        var lastTodo = DateTimeOffset.UtcNow; var lastOrphans = DateTimeOffset.MinValue; var lastRetry = DateTimeOffset.UtcNow;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        int n = 0;
        do
        {
            try
            {
                var now = DateTimeOffset.UtcNow;
                if (UiVisible || n % 12 == 0) ReadLiveSessions();
                if (n % 6 == 5) SaveState(force: false);
                if (now - lastOrphans > TimeSpan.FromHours(3) && ScansRunning == 0) { lastOrphans = now; FindOrphans(); }
                // Work becomes idle, and snoozed items wake up, without any change on the disk.
                if (now - lastTodo > TimeSpan.FromMinutes(5)) { lastTodo = now; _todoRun.Request(); }
                if (now - lastRetry > TimeSpan.FromMinutes(10))
                {
                    lastRetry = now;
                    foreach (var e in Active())
                        if (e.View.Snapshot.State is not RepoState.Ok || now - e.LastFull > TimeSpan.FromHours(24)) Enqueue(e, RefreshScope.Everything);
                }
            }
            catch (Exception e) when (e is not OperationCanceledException) { AppLog.Error("timer", e); }
            n++;
        } while (await timer.WaitForNextTickAsync(_stop.Token));
    }

    void SaveState(bool force)
    {
        bool idle = true;
        foreach (var e in _repos.Values)
        {
            lock (e.Gate) idle &= !e.Running;
            if (!e.Dirty) continue;
            e.Dirty = false;
            var v = e.View;
            if (v.Snapshot.State == RepoState.Ok)
                Index.SaveSnapshot(v.Config.Id, JsonSerializer.Serialize(new CachedRepo(CacheVersion, v.Snapshot, v.Attribution.ToDictionary()), Json));
        }
        // A saved journal position means that everything before it is in the index.
        if (_started && idle && (force || _agents.Values.All(a => !a.Running))) _monitor.SavePositions();
    }

    // ---------- settings ----------

    void OnSettingsChanged(AppSettings old, AppSettings now)
    {
        lock (_settingsLock)
        {
            var before = old.Repos.ToDictionary(r => r.Id);
            foreach (var r in now.Repos)
            {
                var e = _repos.GetOrAdd(r.Id, _ => new(r, Empty(r)));
                before.Remove(r.Id, out var was);
                if (was == r) continue;
                bool branches = was is null || !was.LocalBranches.SequenceEqual(r.LocalBranches);
                lock (e.PublishGate) { e.Config = r; e.View = e.View with { Config = r }; }
                if (r.Monitored && (was is null || !was.Monitored)) Enqueue(e, RefreshScope.Everything);
                else if (r.Monitored && branches) Enqueue(e, new(RefreshParts.Refs));
            }
            foreach (var gone in before.Keys)
            {
                _repos.TryRemove(gone, out _);
                Index.ForgetRepo(gone);
            }
            foreach (var a in _agents.Values)
                if (now.IsTracked(a.Source.AgentId) && !old.IsTracked(a.Source.AgentId)) RequestSync(a.Source.AgentId, SyncRequest.Everything);
        }
        if (!old.Repos.SequenceEqual(now.Repos)) RequestMapAll();
        _targets.Request();
        _todoRun.Request();
        _totals.Request();
        RaiseChanged();
    }

    async Task UpdateTargetsAsync()
    {
        var repos = new List<RepoTarget>();
        foreach (var e in Active())
        {
            var s = e.View.Snapshot;
            if (s.State != RepoState.Ok || s.CommonDir.Length == 0) continue;
            repos.Add(new(s.RepoId, s.CommonDir, s.Worktrees.Where(w => w.Exists).Select(w => (w.Id, w.Path)).ToList(), e.TrackedNoise ??= await ReadNoiseAsync(s)));
        }
        var agents = _agents.Values.Where(a => Settings.Current.IsTracked(a.Source.AgentId)).Select(a => new AgentTarget(a.Source.AgentId, a.Source.Watches, a.Polled = [.. a.Source.PolledFiles])).ToList();
        await _monitor.SetTargetsAsync(new(repos, agents), _stop.Token);
        RaiseChanged();
    }

    /// <summary>Tracked files in "bin" or "obj" are rare, and the test costs some 100 ms. Thus the answer is kept for a week.</summary>
    async Task<IReadOnlyList<string>> ReadNoiseAsync(RepoSnapshot s)
    {
        var saved = Index.GetValue("noise:" + s.RepoId)?.Split('|');
        if (saved is { Length: 2 } && long.TryParse(saved[0], out var ms) && DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeMilliseconds(ms) < TimeSpan.FromDays(7))
            return saved[1].Split(',', StringSplitOptions.RemoveEmptyEntries);
        var l = await _git.FindTrackedNoiseAsync(s.Path, NoiseFolders.Default, _stop.Token);
        Index.SetValue("noise:" + s.RepoId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + "|" + string.Join(',', l));
        return l;
    }

    // ---------- scans ----------

    public void Refresh(string repoId) { if (_repos.TryGetValue(repoId, out var e)) Enqueue(e, RefreshScope.Everything); }
    public void RefreshAll()
    {
        foreach (var e in Active()) Enqueue(e, RefreshScope.Everything);
        foreach (var a in _agents.Values) RequestSync(a.Source.AgentId, SyncRequest.Everything);
    }

    void Enqueue(RepoEntry e, RefreshScope scope)
    {
        if (_stop.IsCancellationRequested || scope.Parts == RefreshParts.None) return;
        lock (e.Gate)
        {
            e.Pending = e.Pending is null ? scope : e.Pending.Merge(scope);
            if (e.Running) return;
            e.Running = true;
        }
        _ = Task.Run(() => DrainAsync(e));
        RaiseChanged();
    }

    async Task DrainAsync(RepoEntry e)
    {
        while (true)
        {
            RefreshScope scope;
            lock (e.Gate)
            {
                if (e.Pending is null || _stop.IsCancellationRequested || !e.Config.Monitored || !_repos.ContainsKey(e.Config.Id)) { e.Pending = null; e.Running = false; break; }
                scope = e.Pending; e.Pending = null;
            }
            try
            {
                await _scanGate.WaitAsync(_stop.Token);
                try { await ScanAsync(e, scope); } finally { _scanGate.Release(); }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                AppLog.Error("scan", ex);
                lock (e.PublishGate) e.View = e.View with { Snapshot = e.View.Snapshot with { State = RepoState.Error, Error = ex.Message } };
            }
        }
        RaiseChanged();
        _todoRun.Request();
    }

    async Task ScanAsync(RepoEntry e, RefreshScope scope)
    {
        var last = e.View.Snapshot;
        if (last.State != RepoState.Ok) scope = RefreshScope.Everything;
        var snap = await _git.ReadAsync(e.Config, last.State == RepoState.Ok ? last : null, scope, Index, _stop.Token);
        if (snap.State == RepoState.Ok)
        {
            if (e.Open is null || (scope.Parts & (RefreshParts.Refs | RefreshParts.Worktrees)) != 0) e.Open = await _git.ReadOpenCommitsAsync(snap, _stop.Token);
            if (scope.Parts == RefreshParts.All && scope.WorktreeIds is null) e.LastFull = DateTimeOffset.UtcNow;
        }
        Publish(e, snap);
        if (snap.State == RepoState.Ok && snap.Branches.Any(b => b.Merge == MergeState.Checking)) StartResolve(e);
    }

    /// <summary>The slow merge tests run one repository at a time, beside the scans.</summary>
    void StartResolve(RepoEntry e)
    {
        lock (e.Gate) { if (e.Resolving) return; e.Resolving = true; }
        _ = Task.Run(async () =>
        {
            try
            {
                await _resolveGate.WaitAsync(_stop.Token);
                try
                {
                    var from = e.View.Snapshot;
                    var done = await _git.ResolveMergesAsync(e.Config, from, Index, _stop.Token);
                    // A scan in the meantime made a newer snapshot. Its next read finds the verdicts in the cache.
                    if (ReferenceEquals(e.View.Snapshot, from)) Publish(e, done); else Enqueue(e, new(RefreshParts.Refs));
                }
                finally { _resolveGate.Release(); }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { AppLog.Error("merge test", ex); }
            finally { lock (e.Gate) e.Resolving = false; RaiseChanged(); }
        });
    }

    void Publish(RepoEntry e, RepoSnapshot snap)
    {
        IReadOnlyList<ActivityEvent> events = [];
        bool catchUp, foldersChanged;
        lock (e.PublishGate)
        {
            var before = e.View.Snapshot;
            var now = DateTimeOffset.UtcNow;
            IReadOnlyDictionary<string, ItemAttribution> attribution = e.View.Attribution;
            if (snap.State == RepoState.Ok)
            {
                bool first = e.Memory is null && (e.Memory = Index.GetRefMemory(snap.RepoId).ToDictionary()).Count == 0;
                (snap, var changed) = RefMemoryKeeper.Apply(snap, e.Memory!, first, now);
                if (changed.Count > 0) Index.SaveRefMemory(snap.RepoId, changed);
                attribution = _attributor.Attribute(snap, e.Open ?? [], Index);
                snap = RefMemoryKeeper.UseAgentDates(snap, attribution);
                e.Baseline ??= before;
                events = SnapshotDiffer.Diff(e.Baseline, snap, attribution, now);
                e.Baseline = SnapshotDiffer.NextBaseline(e.Baseline, snap);
            }
            foldersChanged = before.State != snap.State || before.CommonDir != snap.CommonDir || !Folders(before).SequenceEqual(Folders(snap));
            e.View = new(e.Config, snap, attribution);
            e.Dirty = true;
            catchUp = e.FromCache;
            e.FromCache = false;
        }
        if (events.Count > 0) AddEvents(e, events, catchUp);
        if (foldersChanged) { _targets.Request(); RequestMapAll(); }
        _todoRun.Request();
        RaiseChanged();
    }

    static IEnumerable<string> Folders(RepoSnapshot s) => s.Worktrees.Where(w => w.Exists).Select(w => w.Id + "|" + w.Path);

    /// <summary>New agent records can change who made what, without any change in the repository.</summary>
    void Reattribute(RepoEntry e)
    {
        lock (e.PublishGate)
        {
            var v = e.View;
            if (v.Snapshot.State != RepoState.Ok || e.Open is null) return;
            var a = _attributor.Attribute(v.Snapshot, e.Open, Index);
            e.View = v with { Snapshot = RefMemoryKeeper.UseAgentDates(v.Snapshot, a), Attribution = a };
            e.Dirty = true;
        }
        CompleteActivity(e);
    }

    // ---------- to-do list ----------

    void BuildTodo()
    {
        var now = DateTimeOffset.UtcNow;
        var idle = TimeSpan.FromHours(Math.Max(1, Settings.Current.IdleHours));
        // Agent apps keep sessions open for days. Only one that works, or worked a short time ago, means that somebody cares for the folder.
        var live = _live.Where(l => l.Busy || now - l.UpdatedAt < idle).ToList();
        _todo = TodoBuilder.Build(Repos, _orphans, live, Index.GetAgentWorktrees(), Index.GetTodoMarks(), idle, now);
        RaiseChanged();
    }

    /// <summary>Marks an item as done or snoozed, or opens it again.</summary>
    public void MarkTodo(TodoItem item, TodoState state, DateTimeOffset? until = null)
    {
        Index.SetTodoMark(item.RepoId, item.ItemKey, state == TodoState.Open ? null : new TodoMark(item.Fingerprint, state, until));
        BuildTodo();
    }

    /// <summary>Marks some items in one step. Does not block the caller while an import writes to the index.</summary>
    public Task MarkTodoAsync(IReadOnlyCollection<TodoItem> items, TodoState state, DateTimeOffset? until = null) => Task.Run(() =>
    {
        Index.SetTodoMarks(items.Select(i => (i.RepoId, i.ItemKey, state == TodoState.Open ? null : new TodoMark(i.Fingerprint, state, until))).ToList());
        BuildTodo();
    });

    void FindOrphans()
    {
        var p = AgentPaths.Current;
        var roots = new List<(string, string?)>
        {
            (Path.Combine(p.UserProfile, ".codex", "worktrees"), AgentIds.Codex),
            (Path.Combine(p.UserProfile, ".cursor", "worktrees"), AgentIds.Cursor),
            (Path.Combine(p.UserProfile, ".gemini", "antigravity", "worktrees"), AgentIds.Antigravity)
        };
        foreach (var e in Active()) if (e.View.Snapshot.State == RepoState.Ok) roots.Add((Path.Combine(e.View.Snapshot.Path, ".claude", "worktrees"), AgentIds.Claude));
        _orphans = _git.FindOrphans(roots, _stop.Token);
        _todoRun.Request();
    }
}
