using System.Diagnostics;
using AgentRepos.Core.Git;

namespace AgentRepos.Core.Monitoring;

/// <summary>
/// See <see cref="IChangeMonitor"/>. Repositories are reported after 700 ms without a change, or after 5 s under constant change;
/// agents after 2 s or 10 s. Handlers run on the thread pool, one at a time per target. An exception in a handler is logged and dropped.
/// </summary>
/// <remarks>
/// The journal has no file names. Thus the scope can be wider than the change, never smaller. A status scope can name a worktree
/// that the target does not have yet, or one that was removed a moment ago.
/// Changes of refs/codex and other private refs are not reported: agents write them with every step.
/// </remarks>
public sealed class ChangeMonitor : IChangeMonitor
{
    sealed class Volume
    {
        public JournalReader? Journal;
        public FolderWatcher? Watcher;
        public WatchMap Map = WatchMap.Empty;
        public string? Problem;
        /// <summary>The journal can work later: the drive was missing, or the journal stopped while it was read.</summary>
        public bool TryAgain;
        public int Lost;
        public string? Saved;
    }

    readonly IMonitorState _state;
    readonly MonitorOptions _options;
    readonly Debouncer<RefreshScope> _repos;
    readonly Debouncer<AgentDelta> _agents;
    readonly FilePoller _poller;
    readonly SemaphoreSlim _setup = new(1, 1);
    readonly Lock _gate = new();
    readonly Dictionary<string, Volume> _volumes = new(StringComparer.OrdinalIgnoreCase);
    volatile HashSet<string> _repoIds = [], _agentIds = [];
    volatile bool _disposed;

    public event Action<RepoChange>? RepoChanged;
    public event Action<AgentChange>? AgentChanged;

    public ChangeMonitor(IMonitorState state) : this(state, new()) { }

    internal ChangeMonitor(IMonitorState state, MonitorOptions options)
    {
        (_state, _options) = (state, options);
        _repos = new(TimeProvider.System, options.RepoQuiet, options.RepoLongest, (a, b) => a.Merge(b),
            (id, scope) => { if (!_disposed && _repoIds.Contains(id)) Raise(RepoChanged, new(id, scope)); });
        _agents = new(TimeProvider.System, options.AgentQuiet, options.AgentLongest, (a, b) => a.Merge(b),
            (id, d) => { if (!_disposed && _agentIds.Contains(id)) Raise(AgentChanged, new(id, d.Full, d.Folders, d.Files)); });
        _poller = new(options.PollInterval, (agent, path) => _agents.Post(agent, AgentDelta.File(path), null, 0));
    }

    public IReadOnlyList<VolumeStatus> Status
    {
        get
        {
            lock (_gate)
                return [.. _volumes.OrderBy(v => v.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(v => v.Value.Journal is not null ? new VolumeStatus(v.Key, "Change journal", null) : new VolumeStatus(v.Key, "File watcher", v.Value.Watcher?.Problem ?? v.Value.Problem))];
        }
    }

    internal bool IsIdle => _repos.IsIdle && _agents.IsIdle;
    internal IReadOnlyList<JournalReader> Journals { get { lock (_gate) return [.. _volumes.Values.Select(v => v.Journal).OfType<JournalReader>()]; } }

    public async Task SetTargetsAsync(MonitorTargets targets, CancellationToken ct)
    {
        await _setup.WaitAsync(ct).ConfigureAwait(false);
        // Cancelling ends only the waiting. A set of targets that is half active would lose changes.
        await Task.Run(() => ApplyAsync(targets), CancellationToken.None).WaitAsync(ct).ConfigureAwait(false);
    }

    async Task ApplyAsync(MonitorTargets targets)
    {
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _repoIds = [.. targets.Repos.Select(r => r.RepoId)];
            _agentIds = [.. targets.Agents.Select(a => a.AgentId)];
            _repos.Keep(_repoIds.Contains);
            _agents.Keep(_agentIds.Contains);

            var maps = BuildMaps(targets);
            foreach (var unused in _volumes.Keys.Where(v => !maps.ContainsKey(v)).ToList())
            {
                Volume v;
                lock (_gate) _volumes.Remove(unused, out v!);
                await CloseAsync(v).ConfigureAwait(false);
            }
            foreach (var (name, map) in maps)
            {
                Volume? v;
                lock (_gate) _volumes.TryGetValue(name, out v);
                bool isNew = v is null;
                v ??= new();
                if (v.Journal is null && (isNew || v.TryAgain)) Open(name, v, map);
                else if (v.Journal is not null) { if (!map.SameAs(v.Map)) await v.Journal.SetMapAsync(map).ConfigureAwait(false); }
                else v.Watcher!.SetMap(map);
                lock (_gate) { v.Map = map; _volumes[name] = v; }
            }
            _poller.SetFiles(targets.Agents.SelectMany(a => a.PolledFiles, (a, f) => (a.AgentId, f)));
        }
        finally
        {
            if (_disposed) await CloseAllAsync().ConfigureAwait(false);
            _setup.Release();
        }
    }

    static Dictionary<string, WatchMap> BuildMaps(MonitorTargets targets)
    {
        var roots = new List<(string Volume, WatchRoot Root)>(); var agents = new List<(string Volume, AgentRoot Root)>();
        foreach (var r in targets.Repos)
        {
            var node = new RepoNode(r);
            if (VolumePath.Of(r.CommonDir) is { } c) roots.Add((c.Volume, new(c.Relative, node, null)));
            foreach (var (id, path) in r.Worktrees) if (VolumePath.Of(path) is { } w) roots.Add((w.Volume, new(w.Relative, node, id)));
        }
        foreach (var a in targets.Agents)
            foreach (var w in a.Watches) if (VolumePath.Of(w.Path) is { } p) agents.Add((p.Volume, new(p.Relative, a.AgentId, PathNorm.Native(w.Path), w.Recursive)));
        return roots.Select(r => r.Volume).Concat(agents.Select(a => a.Volume)).Distinct(StringComparer.OrdinalIgnoreCase).ToDictionary(v => v, v => new WatchMap(
            roots.Where(r => r.Volume.Equals(v, StringComparison.OrdinalIgnoreCase)).Select(r => r.Root),
            agents.Where(a => a.Volume.Equals(v, StringComparison.OrdinalIgnoreCase)).Select(a => a.Root)), StringComparer.OrdinalIgnoreCase);
    }

    void Open(string name, Volume v, WatchMap map)
    {
        int error = 0; bool network = VolumePath.IsNetwork(name);
        var journal = network || _options.UseFileWatcher ? null
            : JournalReader.TryOpen(name, _options, (_, batch, since) => Post(batch, name, since), (reader, e) => _ = Task.Run(() => LostAsync(name, reader, e)), out error);
        if (journal is not null)
        {
            v.Watcher?.Dispose();
            lock (_gate) (v.Watcher, v.Journal, v.Problem, v.TryAgain) = (null, journal, null, false);
            // After a loss the saved position is older than the last events, so it would only repeat them.
            journal.Start(map, v.Lost > 0 ? null : JournalPosition.Parse(_state.Load(name)));
            return;
        }
        UseWatcher(name, v, network ? "This is a network drive. " + OnlyWhileRunning : Explain(error), map);
        v.TryAgain = error is UsnNative.ERROR_FILE_NOT_FOUND or UsnNative.ERROR_PATH_NOT_FOUND or UsnNative.ERROR_INVALID_DRIVE or UsnNative.ERROR_NOT_READY;
    }

    void UseWatcher(string name, Volume v, string problem, WatchMap map)
    {
        lock (_gate)
        {
            v.Journal = null;
            v.Watcher ??= new(name, _options.FolderCheck, batch => Post(batch, null, 0));
            v.Problem = problem;
        }
        v.Watcher.SetMap(map);
    }

    /// <summary>The journal was deleted or switched off, or the drive is gone.</summary>
    async Task LostAsync(string name, JournalReader reader, int error)
    {
        await _setup.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed || !_volumes.TryGetValue(name, out var v) || v.Journal != reader) return;
            UseWatcher(name, v, Explain(error), v.Map);
            v.TryAgain = ++v.Lost < 3; // a journal that fails again and again must not cause a full scan each time
            if (_disposed) v.Watcher?.Dispose(); // disposed meanwhile: nobody else knows this watcher
        }
        finally { _setup.Release(); }
    }

    const string OnlyWhileRunning = "Changes are seen only while the app runs.";

    static string Explain(int error) => error switch
    {
        0 or UsnNative.ERROR_INVALID_FUNCTION or UsnNative.ERROR_NOT_SUPPORTED => "This drive has no change journal. " + OnlyWhileRunning,
        UsnNative.ERROR_ACCESS_DENIED => "Windows denies access to the change journal of this drive. " + OnlyWhileRunning,
        UsnNative.ERROR_JOURNAL_NOT_ACTIVE or UsnNative.ERROR_JOURNAL_DELETE_IN_PROGRESS => "The change journal of this drive is switched off. " + OnlyWhileRunning,
        UsnNative.ERROR_FILE_NOT_FOUND or UsnNative.ERROR_PATH_NOT_FOUND or UsnNative.ERROR_INVALID_DRIVE or UsnNative.ERROR_NOT_READY => "The drive is not available.",
        _ => "The change journal of this drive cannot be read" + (error > 0 ? $" (Windows error {error}). " : ". ") + OnlyWhileRunning
    };

    void Post(ChangeBatch batch, string? volume, long since)
    {
        foreach (var (id, scope) in batch.Repos) if (_repoIds.Contains(id)) _repos.Post(id, scope, volume, since);
        foreach (var (id, delta) in batch.Agents) if (_agentIds.Contains(id)) _agents.Post(id, delta, volume, since);
    }

    static void Raise<T>(Action<T>? handlers, T change)
    {
        foreach (var h in Delegate.EnumerateInvocationList(handlers))
            try { h(change); }
            catch (Exception e) { Trace.TraceError("Change handler: " + e); }
    }

    /// <remarks>
    /// A change that was not raised yet, or whose handler still runs, keeps the saved position before it. While a full scope is
    /// pending the old position stays, because then no position is right.
    /// </remarks>
    public void SavePositions()
    {
        List<(string Name, Volume Volume, JournalReader Journal)> journals;
        lock (_gate) journals = [.. _volumes.Where(v => v.Value.Journal is not null).Select(v => (v.Key, v.Value, v.Value.Journal!))];
        foreach (var (name, v, journal) in journals)
        {
            // The order matters: the reader first posts a change and then moves its position.
            if (journal.Position is not { } p) continue;
            long usn = Math.Min(p.Usn, Math.Min(_repos.OldestPending(name), _agents.OldestPending(name)));
            if (usn < 0) continue;
            var text = (p with { Usn = usn }).ToString();
            if (text == v.Saved) continue;
            _state.Save(name, text);
            v.Saved = text;
        }
    }

    static Task CloseAsync(Volume v)
    {
        v.Watcher?.Dispose();
        return v.Journal?.StopAsync() ?? Task.CompletedTask;
    }

    Task CloseAllAsync()
    {
        lock (_gate)
        {
            var all = _volumes.Values.Select(CloseAsync).ToArray();
            _volumes.Clear();
            return Task.WhenAll(all);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _repos.Dispose(); _agents.Dispose(); _poller.Dispose();
        // Does not wait for handlers or for a long change of targets: that one closes its own readers at its end.
        try { await CloseAllAsync().WaitAsync(TimeSpan.FromMilliseconds(900)).ConfigureAwait(false); } catch (TimeoutException) { }
    }
}
