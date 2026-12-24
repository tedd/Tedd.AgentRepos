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
    const int CacheVersion = 4;
    // Only nulls are left out. "false" must be written, because some properties are true when they are missing.
    static readonly JsonSerializerOptions Json = new() { IgnoreReadOnlyProperties = true, DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    readonly IRepoReader _git;
    readonly IChangeMonitor _monitor;
    readonly IAttributor _attributor;
    readonly EngineTimes _times;
    readonly AgentPaths _paths;
    readonly CancellationTokenSource _stop = new();
    readonly ConcurrentDictionary<string, RepoEntry> _repos = new();
    readonly SemaphoreSlim _scanGate = new(3), _resolveGate = new(1), _targetsGate = new(1);
    readonly Coalescer _raise, _targets, _todoRun;
    readonly Lock _settingsLock = new(), _todoLock = new(), _saveLock = new();
    /// <summary>Held while a change of the monitor is handed over, so that no journal position is saved between a change and its scan.</summary>
    readonly Lock _reportLock = new();
    readonly RetryPlan _retry;
    Task? _housekeeping;
    DateTimeOffset _startedAt, _lastOrphans = DateTimeOffset.MinValue;
    volatile IReadOnlyList<TodoItem> _todo = [];
    volatile IReadOnlyList<OrphanFolder> _orphans = [];
    volatile bool _started, _orphansWanted, _saveSoon;

    public SettingsStore Settings { get; }
    public IndexStore Index { get; }

    /// <summary>Something that the user interface shows has changed. Joined: at most some times per second.</summary>
    public event Action? Changed;
    /// <summary>Changes that the user must hear about, already filtered by the notification settings.</summary>
    public event Action<Notice>? NoticeRaised;

    // Keys of a retry plan. No worktree folder can have such a name.
    const string Whole = "*", Merges = "*merges", Targets = "*targets", Map = "*map";

    sealed class RepoEntry(RepoConfig config, RepoView view, EngineTimes times)
    {
        public readonly Lock Gate = new();
        /// <summary>Held while a new view is made, so that two results are never mixed.</summary>
        public readonly Lock PublishGate = new();
        public volatile RepoConfig Config = config;
        public volatile RepoView View = view;
        public RefreshScope? Pending;
        public bool Running, Resolving, Dirty;
        /// <summary>The view comes from the last run of the app. The first scan that works shows what changed in the meantime.</summary>
        public volatile bool FromCache;
        /// <summary>The changes from the time when the app was closed are not all read yet.</summary>
        public volatile bool CatchUp;
        /// <summary>The next scan is compared with this. See <see cref="SnapshotDiffer.NextBaseline"/>.</summary>
        public RepoSnapshot? Baseline;
        public volatile IReadOnlyList<CommitInfo>? Open;
        public Dictionary<string, RefMemory>? Memory;
        public DateTimeOffset LastFull;
        /// <summary>Grows when the monitoring goes off or on. Nobody reports the changes in between, so a scan that started before does not count as a full one.</summary>
        public int Watch;
        /// <summary>What could not be read: worktree ids, or one of the constants above.</summary>
        public readonly RetryPlan Retry = new(times.Retry);
        /// <summary>Missing worktrees whose folder is back, and when they were read again for that reason.</summary>
        public readonly Dictionary<string, DateTimeOffset> Returned = [];
        public bool Busy { get { lock (Gate) return Running || Resolving; } }
    }

    /// <param name="LastFull">Time of the last scan of everything. Default: the next start must read everything.</param>
    /// <param name="Baseline">Only the branches and worktrees whose state is not known in <paramref name="Snapshot"/>, with the last known state. See <see cref="SnapshotDiffer.NextBaseline"/>.</param>
    sealed record CachedRepo(int Version, DateTimeOffset LastFull, RepoSnapshot Snapshot, Dictionary<string, ItemAttribution> Attribution, RepoSnapshot? Baseline = null);

    public TrackerEngine(SettingsStore settings, IndexStore index, IRepoReader git, IChangeMonitor monitor, IAttributor attributor, IReadOnlyList<IAgentSource> sources)
        : this(settings, index, git, monitor, attributor, sources, new(), AgentPaths.Current) { }

    internal TrackerEngine(SettingsStore settings, IndexStore index, IRepoReader git, IChangeMonitor monitor, IAttributor attributor, IReadOnlyList<IAgentSource> sources, EngineTimes times, AgentPaths paths)
    {
        Settings = settings; Index = index; _git = git; _monitor = monitor; _attributor = attributor; _times = times; _paths = paths; _retry = new(times.Retry);
        _raise = new("ui", TimeSpan.FromMilliseconds(120), () => { Changed?.Invoke(); return Task.CompletedTask; }, _stop.Token);
        _targets = new("monitor", TimeSpan.FromMilliseconds(400), UpdateTargetsAsync, _stop.Token);
        _todoRun = new("todo", TimeSpan.FromMilliseconds(250), () => { BuildTodo(); return Task.CompletedTask; }, _stop.Token);
        _map = new("map", times.Map, MapAsync, _stop.Token);
        _totals = new("totals", TimeSpan.FromSeconds(1), ReadTotalsAsync, _stop.Token);
        _notices = new("notices", times.Notice, SendNoticesAsync, _stop.Token);
        foreach (var s in sources) _agents[s.AgentId] = new(s, times);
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

    /// <summary>After a failed scan the data of the last good one stays. It is still the best answer, and work in it must not disappear.</summary>
    static bool HasData(RepoSnapshot s) => s.State == RepoState.Ok || s is { State: RepoState.Error, CommonDir.Length: > 0, Branches.Count: > 0 };
    bool IsListed(RepoEntry e) => _repos.GetValueOrDefault(e.Config.Id) == e;

    // ---------- start and stop ----------

    void LoadCache()
    {
        var saved = Index.LoadSnapshots();
        foreach (var r in Settings.Current.Repos)
        {
            var e = new RepoEntry(r, Empty(r), _times);
            if (saved.TryGetValue(r.Id, out var json))
                try
                {
                    if (JsonSerializer.Deserialize<CachedRepo>(json, Json) is { Version: CacheVersion } c)
                    {
                        e.View = new(r, c.Snapshot, c.Attribution);
                        e.Baseline = SnapshotDiffer.NextBaseline(c.Baseline, c.Snapshot);
                        e.FromCache = e.CatchUp = true;
                        e.LastFull = c.LastFull;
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
        _startedAt = DateTimeOffset.UtcNow;
        Settings.Changed += OnSettingsChanged;
        Index.ConversationsChanged += OnConversationsChanged;
        _monitor.RepoChanged += c => { lock (_reportLock) if (_repos.TryGetValue(c.RepoId, out var e)) Enqueue(e, c.Scope); };
        _monitor.AgentChanged += c => { lock (_reportLock) RequestSync(c.AgentId, new(c.Full, c.Folders, c.Files)); };
        _housekeeping = Task.Run(async () =>
        {
            // The branch and worktree lists are cheap. Uncommitted work comes from the journal, or from the first full scan.
            foreach (var e in Active()) Enqueue(e, e.FromCache && e.LastFull != default ? new RefreshScope(RefreshParts.Refs | RefreshParts.Worktrees | RefreshParts.Stashes) : RefreshScope.Everything);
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
        Try("settings", Settings.Flush); // first, because nothing else can give them again
        Try("save", () => SaveState(force: true));
        await _stop.CancelAsync();
        try { await _monitor.DisposeAsync(); } catch (Exception e) { AppLog.Error("stop", e); }
        if (_housekeeping is not null) try { await _housekeeping.WaitAsync(TimeSpan.FromSeconds(3)); } catch (OperationCanceledException) { } catch (Exception e) { AppLog.Error("stop", e); }
        // Syncs stop between two batches. The index refuses writes after this, and the cursors are saved with the data.
        for (int i = 0; i < 40 && _agents.Values.Any(a => a.Running); i++) await Task.Delay(50);
        Index.Dispose();
    }

    IEnumerable<RepoEntry> Active() => Settings.Current.Repos.Where(r => r.Monitored).Select(r => _repos.GetValueOrDefault(r.Id)).OfType<RepoEntry>();

    /// <summary>One part that fails must not stop the others.</summary>
    void Try(string what, Action work) { try { work(); } catch (Exception e) when (!_stop.IsCancellationRequested) { AppLog.Error(what, e); } catch (OperationCanceledException) { } }

    async Task HousekeepingAsync()
    {
        var now = DateTimeOffset.UtcNow;
        DateTimeOffset todo = now, daily = now, saved = now, looked = now, live = DateTimeOffset.MinValue;
        bool Due(ref DateTimeOffset last, TimeSpan every) { if (now - last < every) return false; last = now; return true; }
        bool toldSettings = false;

        using var timer = new PeriodicTimer(_times.Tick);
        do
        {
            now = DateTimeOffset.UtcNow;
            if (Due(ref live, TimeSpan.FromMinutes(1)) || UiVisible) Try("live sessions", ReadLiveSessions);
            Try("catch-up", () => EndCatchUp(now));
            // Not at once: Windows shows no pop-up before the app has made its window.
            if (!toldSettings && now - _startedAt > _times.CatchUp) { toldSettings = true; Try("settings", TellSettingsProblem); }
            Try("retry", () => RetryFailed(now));
            if (Due(ref looked, _times.Look)) Try("missing worktrees", () => FindReturnedWorktrees(now));
            if (Due(ref saved, _times.Save) || _saveSoon) Try("save", () => SaveState(force: false));
            // The first search waits until all repositories are known, because their folders are searched too.
            if (now - _lastOrphans > (_orphansWanted ? _times.Look : TimeSpan.FromHours(3)) && !Active().Any(e => e.Running && e.View.Snapshot.State == RepoState.NotScanned))
            {
                _lastOrphans = now; _orphansWanted = false;
                Try("orphan folders", FindOrphans);
            }
            // Work becomes idle, and snoozed items wake up, without any change on the disk.
            if (Due(ref todo, TimeSpan.FromMinutes(5))) _todoRun.Request();
            if (Due(ref daily, TimeSpan.FromMinutes(10)))
                foreach (var e in Active()) if (e.View.Snapshot.State == RepoState.Ok && now - e.LastFull > TimeSpan.FromHours(24)) Enqueue(e, RefreshScope.Everything);
        } while (await timer.WaitForNextTickAsync(_stop.Token));
    }

    /// <summary>Tries again what could not be read, when its time has come.</summary>
    void RetryFailed(DateTimeOffset now)
    {
        foreach (var e in Active())
        {
            var due = e.Retry.TakeDue(now);
            if (due.Remove(Merges)) StartResolve(e);
            if (due.Remove(Whole)) Enqueue(e, RefreshScope.Everything);
            else if (due.Count > 0) Enqueue(e, new(RefreshParts.Status, due.ToHashSet()));
        }
        foreach (var a in _agents.Values) if (a.Retry.TakeDue(now).Count > 0) RetrySync(a);
        var own = _retry.TakeDue(now);
        if (own.Contains(Targets)) _targets.Request();
        if (own.Contains(Map)) _map.Request();
    }

    /// <summary>A drive or a folder comes back without any change in the repository, and the monitor watches only folders that exist.</summary>
    void FindReturnedWorktrees(DateTimeOffset now)
    {
        foreach (var e in Active())
        {
            if (!HasData(e.View.Snapshot)) continue;
            HashSet<string>? back = null;
            foreach (var w in e.View.Snapshot.Worktrees)
                if (w.Exists) e.Returned.Remove(w.Id);
                // When the scan still calls it missing, there is no reason to ask again so soon.
                else if (IsBack(w) && (!e.Returned.TryGetValue(w.Id, out var last) || now - last > TimeSpan.FromMinutes(10))) { e.Returned[w.Id] = now; (back ??= []).Add(w.Id); }
            if (back is not null) Enqueue(e, new(RefreshParts.Worktrees | RefreshParts.Status, back));
        }

        // A server that does not answer blocks the test for a long time, so network paths are never touched.
        static bool IsBack(WorktreeInfo w) => w.Missing != WorktreeMissing.NetworkPath && PathNorm.Native(w.Path) is { Length: > 0 } p
            && !VolumePath.IsNetwork(Path.GetPathRoot(p) ?? p) && File.Exists(Path.Combine(p, ".git"));
    }

    void SaveState(bool force)
    {
        lock (_saveLock)
        {
            _saveSoon = false;
            foreach (var e in _repos.Values)
            {
                if (!e.Dirty) continue;
                RepoView v; RepoSnapshot? good, known; DateTimeOffset full;
                lock (e.PublishGate)
                {
                    e.Dirty = false; v = e.View;
                    // After a failed scan the last good state stays in the index. The position in the journal moves on, so the next start must read everything.
                    (good, full) = v.Snapshot.State == RepoState.Ok ? (v.Snapshot, e.LastFull) : (e.Baseline, default);
                    known = good is null ? null : SnapshotDiffer.NextBaseline(e.Baseline, good);
                }
                if (good is not { State: RepoState.Ok }) continue;
                known = ReferenceEquals(known, good) ? null : known! with { Branches = [.. known.Branches.Except(good.Branches)], Worktrees = [.. known.Worktrees.Except(good.Worktrees)], Stashes = [], Hidden = [] };
                try
                {
                    var json = JsonSerializer.Serialize(new CachedRepo(CacheVersion, full, good, v.Attribution.ToDictionary(), known), Json);
                    lock (e.PublishGate) if (IsListed(e)) Index.SaveSnapshot(v.Config.Id, json);
                }
                catch { e.Dirty = true; throw; }
            }
            // A saved journal position means that everything before it is in the index.
            lock (_reportLock)
                if (_started && !_repos.Values.Any(e => e.Dirty || e.Running) && (force || _agents.Values.All(a => !a.Running))) _monitor.SavePositions();
        }
    }

    /// <summary>
    /// Saves everything at once, for the end of the Windows session. Can be called from any thread and returns after less than a second,
    /// also when an import still writes to the index.
    /// </summary>
    public void SaveNow()
    {
        if (!_started || _stop.IsCancellationRequested) return;
        try { Task.Run(() => SaveState(force: true)).Wait(TimeSpan.FromMilliseconds(800)); } catch (AggregateException e) { AppLog.Error("save", e); }
    }

    // ---------- settings ----------

    void OnSettingsChanged(AppSettings old, AppSettings now)
    {
        lock (_settingsLock)
        {
            var before = old.Repos.ToDictionary(r => r.Id);
            foreach (var r in now.Repos)
            {
                var e = _repos.GetOrAdd(r.Id, _ => new(r, Empty(r), _times));
                before.Remove(r.Id, out var was);
                if (was == r) continue;
                bool branches = was is null || !was.LocalBranches.SequenceEqual(r.LocalBranches);
                lock (e.PublishGate)
                {
                    e.Config = r; e.View = e.View with { Config = r };
                    // Until the next full scan ends, also a new start must read everything.
                    if (was is not null && was.Monitored != r.Monitored) { e.LastFull = default; e.Watch++; e.Dirty = _saveSoon = true; }
                }
                if (r.Monitored && (was is null || !was.Monitored)) Enqueue(e, RefreshScope.Everything);
                else if (r.Monitored && branches) Enqueue(e, new(RefreshParts.Refs));
            }
            foreach (var gone in before.Keys) if (_repos.TryRemove(gone, out var e)) Forget(e);
            foreach (var a in _agents.Values)
                if (now.IsTracked(a.Source.AgentId) && !old.IsTracked(a.Source.AgentId)) RequestSync(a.Source.AgentId, SyncRequest.Everything);
        }
        if (!old.Repos.SequenceEqual(now.Repos)) { RequestMapAll(); _orphansWanted = true; }
        _targets.Request();
        _todoRun.Request();
        _totals.Request();
        RaiseChanged();
    }

    /// <summary>Deletes the rows of a repository that is not in the list any more. Waits for a scan that writes its result now, but not on the thread of the window.</summary>
    void Forget(RepoEntry e) => Task.Run(() => Try("forget", () =>
    {
        lock (e.PublishGate)
        {
            string Key(RepoEntry x) => PathNorm.Key(x.View.Snapshot.CommonDir is { Length: > 0 } c ? c : x.Baseline?.CommonDir);
            var key = Key(e);
            // The merge tests belong to the git folder, and two entries of the list can have the same one.
            Index.ForgetRepo(e.Config.Id, _repos.Values.Any(o => Key(o) == key) ? null : key);
        }
    }));

    async Task UpdateTargetsAsync()
    {
        await _targetsGate.WaitAsync(_stop.Token);
        try
        {
            // Read after all waiting, so that an older list of worktrees never replaces a newer one.
            var repos = Active().Select(e => e.View.Snapshot).Where(s => s.CommonDir.Length > 0 && HasData(s))
                .Select(s => new RepoTarget(s.RepoId, s.CommonDir, s.Worktrees.Where(w => w.Exists).Select(w => (w.Id, w.Path)).ToList(), Ignored(s).ToList())).ToList();
            var agents = _agents.Values.Where(a => Settings.Current.IsTracked(a.Source.AgentId)).Select(a => new AgentTarget(a.Source.AgentId, a.Source.Watches, a.Polled = [.. a.Source.PolledFiles])).ToList();
            await _monitor.SetTargetsAsync(new(repos, agents), _stop.Token);
            _watchedSince ??= DateTimeOffset.UtcNow;
            _retry.Done(Targets);
        }
        catch (Exception e) when (!_stop.IsCancellationRequested) { AppLog.Error("monitor", e); _retry.Failed(Targets, DateTimeOffset.UtcNow); }
        finally { _targetsGate.Release(); }
        RaiseChanged();
    }

    // ---------- scans ----------

    public void Refresh(string repoId) { if (_repos.TryGetValue(repoId, out var e)) { _orphansWanted = true; Enqueue(e, RefreshScope.Everything); } }
    public void RefreshAll()
    {
        _orphansWanted = true;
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
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            catch (Exception ex)
            {
                AppLog.Error("scan", ex);
                lock (e.PublishGate) { e.View = e.View with { Snapshot = e.View.Snapshot with { State = RepoState.Error, Error = ex.Message } }; e.Dirty = true; }
                e.Retry.Failed(Whole, DateTimeOffset.UtcNow);
            }
        }
        RaiseChanged();
        _todoRun.Request();
    }

    async Task ScanAsync(RepoEntry e, RefreshScope scope)
    {
        var last = e.View.Snapshot; int watch = e.Watch;
        if (last.State != RepoState.Ok) scope = RefreshScope.Everything;
        var snap = await _git.ReadAsync(e.Config, HasData(last) ? last : null, scope, Index, _stop.Token);
        if (snap.State == RepoState.Ok && (e.Open is null || (scope.Parts & (RefreshParts.Refs | RefreshParts.Worktrees)) != 0)) e.Open = await _git.ReadOpenCommitsAsync(snap, _stop.Token);
        Publish(e, snap, full: scope is { Parts: RefreshParts.All, WorktreeIds: null } ? watch : null);
        PlanNext(e, snap, scope);
        if (snap.State == RepoState.Ok && snap.Branches.Any(b => b.Merge == MergeState.Checking)) StartResolve(e);
    }

    /// <summary>
    /// "Not read" must not stay for hours. A folder whose status this scan did not try to read is read at once, for example a new worktree.
    /// What failed is tried again later.
    /// </summary>
    void PlanNext(RepoEntry e, RepoSnapshot snap, RefreshScope scope)
    {
        var now = DateTimeOffset.UtcNow;
        if (snap.State != RepoState.Ok) { e.Retry.Failed(Whole, now); return; }
        var unknown = snap.Worktrees.Where(w => w.Exists && (w.StatusError is not null || w.Work is null)).Select(w => w.Id).ToHashSet();
        e.Retry.Keep(k => k == Merges || unknown.Contains(k));
        var tried = unknown.Where(id => scope.Parts.HasFlag(RefreshParts.Status) && (scope.WorktreeIds is null || scope.WorktreeIds.Contains(id))).ToList();
        foreach (var id in tried) e.Retry.Failed(id, now);
        unknown.RemoveWhere(e.Retry.Has);
        if (unknown.Count > 0) Enqueue(e, new(RefreshParts.Status, unknown));
    }

    /// <summary>The slow merge tests run one repository at a time, beside the scans.</summary>
    void StartResolve(RepoEntry e)
    {
        lock (e.Gate) { if (e.Resolving) return; e.Resolving = true; }
        _ = Task.Run(async () =>
        {
            bool current = true;
            try
            {
                await _resolveGate.WaitAsync(_stop.Token);
                try
                {
                    var from = e.View.Snapshot;
                    if (from.State == RepoState.Ok && e.Config.Monitored && IsListed(e))
                    {
                        var done = await _git.ResolveMergesAsync(e.Config, from, Index, _stop.Token);
                        current = Publish(e, done, from);
                        if (done.Branches.Any(b => b.Merge == MergeState.Checking)) e.Retry.Failed(Merges, DateTimeOffset.UtcNow); else e.Retry.Done(Merges);
                    }
                }
                finally { _resolveGate.Release(); }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            catch (Exception ex) { AppLog.Error("merge test", ex); e.Retry.Failed(Merges, DateTimeOffset.UtcNow); }
            finally { lock (e.Gate) e.Resolving = false; }
            // A scan in the meantime made a newer snapshot. The next read finds the verdicts in the cache.
            if (!current) Enqueue(e, new(RefreshParts.Refs));
            RaiseChanged();
        });
    }

    /// <param name="expected">The snapshot that <paramref name="snap"/> was made from, when it is not a new scan.</param>
    /// <param name="full">Only after a scan of everything: the value of <see cref="RepoEntry.Watch"/> at its start.</param>
    /// <returns>False when the repository has a newer snapshot than <paramref name="expected"/>. Then nothing is published.</returns>
    bool Publish(RepoEntry e, RepoSnapshot snap, RepoSnapshot? expected = null, int? full = null)
    {
        int events = 0;
        bool foldersChanged, ignoredChanged;
        lock (e.PublishGate)
        {
            var before = e.View.Snapshot;
            if (expected is not null && !ReferenceEquals(before, expected)) return false;
            if (!IsListed(e)) return true; // removed during the scan: nothing of it may be written any more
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
                events = AddEvents(e, snap, SnapshotDiffer.Diff(e.Baseline, snap, attribution, now), now);
                e.Baseline = SnapshotDiffer.NextBaseline(e.Baseline, snap);
                // Only a scan that worked can show what changed while the app was closed.
                e.FromCache = false;
                if (full == e.Watch) e.LastFull = now;
            }
            foldersChanged = HasData(before) != HasData(snap) || before.CommonDir != snap.CommonDir || !Folders(before).SequenceEqual(Folders(snap));
            ignoredChanged = !Ignored(before).SequenceEqual(Ignored(snap));
            e.View = new(e.Config, snap, attribution);
            e.Dirty = true;
        }
        if (events > 0) ActivityChanged?.Invoke();
        if (foldersChanged || ignoredChanged) _targets.Request();
        if (foldersChanged) { RequestMapAll(); _orphansWanted = true; }
        _todoRun.Request();
        RaiseChanged();
        return true;
    }

    static IEnumerable<string> Folders(RepoSnapshot s) => s.Worktrees.Where(w => w.Exists).Select(w => w.Id + "|" + w.Path);
    static IEnumerable<(string, string)> Ignored(RepoSnapshot s) => s.Worktrees.Where(w => w.Exists && w.Work is not null).SelectMany(w => w.Work!.IgnoredFolders, (w, n) => (w.Id, n));

    /// <summary>New agent records can change who made what, without any change in the repository.</summary>
    void Reattribute(RepoEntry e)
    {
        lock (e.PublishGate)
        {
            var v = e.View;
            if (!HasData(v.Snapshot) || e.Open is null || !IsListed(e)) return;
            var a = _attributor.Attribute(v.Snapshot with { State = RepoState.Ok }, e.Open, Index);
            e.View = v with { Snapshot = RefMemoryKeeper.UseAgentDates(v.Snapshot, a), Attribution = a };
            e.Dirty = true;
        }
        CompleteActivity(e);
    }

    // ---------- to-do list ----------

    internal void BuildTodo()
    {
        // One at a time: a list that was made before a mark must not replace the list with the mark.
        lock (_todoLock)
        {
            var now = DateTimeOffset.UtcNow;
            var idle = TimeSpan.FromHours(Math.Max(1, Settings.Current.IdleHours));
            // Agent apps keep sessions open for days. Only one that works, or worked a short time ago, means that somebody cares for the folder.
            var live = _live.Where(l => l.Busy || now - l.UpdatedAt < idle).ToList();
            // A repository that is off has no items, so its leftover folders have none either.
            var off = Settings.Current.Repos.Where(r => !r.Monitored).Select(r => PathNorm.Key(_repos.GetValueOrDefault(r.Id)?.View.Snapshot.CommonDir is { Length: > 0 } c ? c : Path.Combine(r.Path, ".git"))).ToList();
            var orphans = _orphans.Where(o => !off.Exists(c => PathNorm.IsUnder(PathNorm.Key(o.GitDirTarget), c))).ToList();
            _todo = TodoBuilder.Build(Repos, orphans, live, Index.GetAgentWorktrees(), Index.GetTodoMarks(), idle, now);
        }
        RaiseChanged();
    }

    /// <summary>Marks an item as done or snoozed, or opens it again.</summary>
    public void MarkTodo(TodoItem item, TodoState state, DateTimeOffset? until = null)
    {
        Index.SetTodoMark(item.RepoId, item.MarkKey, state == TodoState.Open ? null : new TodoMark(item.Fingerprint, state, until));
        BuildTodo();
    }

    /// <summary>Marks some items in one step. Does not block the caller while an import writes to the index.</summary>
    public Task MarkTodoAsync(IReadOnlyCollection<TodoItem> items, TodoState state, DateTimeOffset? until = null) => Task.Run(() =>
    {
        Index.SetTodoMarks(items.Select(i => (i.RepoId, i.MarkKey, state == TodoState.Open ? null : new TodoMark(i.Fingerprint, state, until))).ToList());
        BuildTodo();
    });

    void FindOrphans()
    {
        var roots = new List<(string, string?)>
        {
            (Path.Combine(_paths.UserProfile, ".codex", "worktrees"), AgentIds.Codex),
            (Path.Combine(_paths.UserProfile, ".cursor", "worktrees"), AgentIds.Cursor),
            (Path.Combine(_paths.UserProfile, ".gemini", "antigravity", "worktrees"), AgentIds.Antigravity)
        };
        foreach (var e in Active()) if (HasData(e.View.Snapshot)) roots.Add((Path.Combine(e.View.Snapshot.Path, ".claude", "worktrees"), AgentIds.Claude));
        _orphans = _git.FindOrphans(roots, _stop.Token);
        _todoRun.Request();
    }
}
