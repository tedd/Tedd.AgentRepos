using AgentRepos.Core.Git;

namespace AgentRepos.Core.Monitoring;

/// <summary>
/// For volumes without a journal that can be read: one FileSystemWatcher per target folder that is not in another one.
/// Unlike the journal it knows file names, but it loses events in a storm, sees nothing while the app is closed, and its
/// handles stop the user from renaming a parent of a watched folder.
/// </summary>
internal sealed class FolderWatcher : IDisposable
{
    const int FlushDelay = 250;

    readonly string _volume;
    readonly TimeSpan _checkInterval;
    readonly Action<ChangeBatch> _changed;
    readonly Lock _gate = new();     // batch and state
    readonly Lock _setup = new();    // starting and stopping watchers, which can block on a network drive
    readonly Dictionary<(string Path, bool Recursive), FileSystemWatcher> _watchers = [];
    readonly Dictionary<string, bool> _present = new(StringComparer.OrdinalIgnoreCase);
    readonly Timer _flush, _check;
    volatile WatchMap _map = WatchMap.Empty;
    ChangeBatch _batch = new();
    /// <summary>New targets. Reported when their watcher runs.</summary>
    ChangeBatch _added = new();
    bool _disposed;

    /// <summary>Plain words, or null when all existing folders are watched.</summary>
    public string? Problem { get; private set; }

    public FolderWatcher(string volume, TimeSpan checkInterval, Action<ChangeBatch> changed)
    {
        (_volume, _checkInterval, _changed) = (volume, checkInterval, changed);
        _flush = new(_ => Flush());
        _check = new(_ => Check());
    }

    /// <summary>
    /// Replaces the targets and returns at once, because a network drive can block for long. There is no history to look into,
    /// so each new target is reported as changed after its watcher runs. Thus nothing is lost meanwhile.
    /// </summary>
    public void SetMap(WatchMap map)
    {
        lock (_gate)
        {
            if (_disposed) return;
            foreach (var r in map.Roots) if (!_map.Reported(r)) _added.AddAll(r);
            foreach (var a in map.Agents) if (!_map.Reported(a)) _added.AddAll(a);
            _map = map;
            _check.Change(0, Timeout.Infinite);
        }
    }

    /// <summary>Starts missing watchers, stops the ones that are not needed, and finds folders that disappeared or came back.</summary>
    void Check()
    {
        lock (_setup)
        {
            WatchMap map; ChangeBatch added;
            lock (_gate)
            {
                if (_disposed) return;
                map = _map;
                (added, _added) = (_added, new());
            }
            foreach (var path in _present.Keys) if (!map.IsRoot(path)) _present.Remove(path);
            foreach (var node in map.Nodes)
            {
                bool exists = Directory.Exists(Full(node.Path));
                if (_present.TryGetValue(node.Path, out bool before) && before != exists) Post(b => { if (exists) b.AddBack(node); else b.AddGone(node); });
                _present[node.Path] = exists;
            }
            var wanted = Wanted(map);
            foreach (var (key, w) in _watchers) if (!wanted.Contains(key) || !_present[key.Path] || !w.EnableRaisingEvents) { w.Dispose(); _watchers.Remove(key); }
            int failed = 0;
            foreach (var key in wanted)
                if (_present[key.Path] && !_watchers.ContainsKey(key) && !Start(key)) failed++;
            Problem = failed > 0 ? "Windows does not report changes for some folders on this drive. Refresh these repositories by hand." : null;
            if (!added.IsEmpty) _changed(added);
            lock (_gate)
            {
                if (_disposed) StopAll();
                else if (_map == map) _check.Change(map.Nodes.Count == 0 ? Timeout.InfiniteTimeSpan : _checkInterval, Timeout.InfiniteTimeSpan);
            }
        }
    }

    static HashSet<(string Path, bool Recursive)> Wanted(WatchMap map)
    {
        var tree = map.Nodes.Where(n => n.Roots.Count > 0 || n.Agents.Exists(a => a.Recursive)).Select(n => n.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool Covered(string path)
        {
            for (int cut = path.LastIndexOf('\\'); cut >= 0; cut = cut == 0 ? -1 : path.LastIndexOf('\\', cut - 1)) if (tree.Contains(path[..cut])) return true;
            return false;
        }
        return [.. map.Nodes.Where(n => !Covered(n.Path)).Select(n => (n.Path, tree.Contains(n.Path)))];
    }

    bool Start((string Path, bool Recursive) key)
    {
        FileSystemWatcher? w = null;
        try
        {
            w = new(Full(key.Path))
            {
                IncludeSubdirectories = key.Recursive, InternalBufferSize = 64 * 1024, // the most that works on a network share; the default of 8 KB overflows in a build
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
            };
            w.Changed += (_, e) => Add(e.FullPath, e.ChangeType);
            w.Created += (_, e) => Add(e.FullPath, e.ChangeType);
            w.Deleted += (_, e) => Add(e.FullPath, e.ChangeType);
            w.Renamed += (_, e) => { Add(e.OldFullPath, e.ChangeType); Add(e.FullPath, e.ChangeType); };
            w.Error += (_, _) => OnError(key.Path);
            w.EnableRaisingEvents = true;
            _watchers[key] = w;
            return true;
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or PlatformNotSupportedException)
        {
            w?.Dispose();
            return false;
        }
    }

    /// <summary>Events were lost, or the folder is gone and the watcher has stopped.</summary>
    void OnError(string path)
    {
        Post(b =>
        {
            foreach (var node in _map.Nodes)
                if (node.Path.StartsWith(path, StringComparison.OrdinalIgnoreCase) && (node.Path.Length == path.Length || node.Path[path.Length] == '\\'))
                {
                    foreach (var r in node.Roots) b.AddAll(r);
                    foreach (var a in node.Agents) b.AddAll(a);
                }
        });
        CheckSoon();
    }

    /// <summary>On the thread of the watcher. Must be fast, else its buffer overflows.</summary>
    void Add(string full, WatcherChangeTypes type)
    {
        if (full.Length < _volume.Length) return;
        var path = full.AsSpan(_volume.Length - 1);
        int cut = path.LastIndexOf('\\');
        if (cut < 0) return;
        var map = _map; var name = path[(cut + 1)..];
        if (type != WatcherChangeTypes.Changed && map.IsRootOrAbove(path)) CheckSoon();
        var c = map.Classify(path[..cut]);
        if (c.IsSilent) return;
        var own = type == WatcherChangeTypes.Changed ? map.Classify(path) : null;
        lock (_gate)
        {
            if (_disposed) return;
            bool wasEmpty = _batch.IsEmpty;
            foreach (var hit in c.Hits)
                // "Changed" of an ignored build folder, or of another worktree in this one, says only that something in it changed.
                if (hit.Kind is not (DirKind.Files or DirKind.Module) || own is null || own.Hits.Any(h => h.Root == hit.Root)) Apply(hit, name, type);
            if (!name.EndsWith("-shm", StringComparison.OrdinalIgnoreCase)) foreach (var a in c.Agents) _batch.AddFolder(a.Root.AgentId, a.Folder);
            if (wasEmpty && !_batch.IsEmpty) _flush.Change(FlushDelay, Timeout.Infinite);
        }
    }

    void Apply(in DirHit hit, ReadOnlySpan<char> name, WatcherChangeTypes type)
    {
        const RefreshParts refs = RefreshParts.Refs, worktrees = RefreshParts.Worktrees;
        var repo = hit.Root.Repo;
        var id = hit.Root.WorktreeId ?? (hit.AdminId is null ? "" : repo.WorktreeId(hit.AdminId));
        bool changed = type == WatcherChangeTypes.Changed;
        switch (hit.Kind)
        {
            case DirKind.Files: _batch.Add(repo, RefreshParts.Status, id); break;
            case DirKind.Module: if (!name.EndsWith(".lock", StringComparison.OrdinalIgnoreCase)) _batch.Add(repo, RefreshParts.Status, id); break;
            case DirKind.GitTop or DirKind.WorktreeAdmin:
                // "worktrees" itself changes with each entry in it. The entries are reported one level below.
                if (!changed || !name.Equals("worktrees", StringComparison.OrdinalIgnoreCase)) _batch.Add(repo, GitFiles.PartsOf(name), id);
                break;
            case DirKind.WorktreeRefTable: _batch.Add(repo, GitFiles.Any, id); break;
            case DirKind.WorktreeList: if (!changed) _batch.Add(repo, worktrees | refs, null); break;
            // Git renames "name.lock" over an existing ref, and Windows reports this as "Changed", the same as for a folder in which something changed.
            case DirKind.Refs: if (!name.EndsWith(".lock", StringComparison.OrdinalIgnoreCase)) _batch.Add(repo, refs, null); break;
            case DirKind.RefTable: _batch.Add(repo, worktrees | refs | RefreshParts.Stashes, null); break;
            case DirKind.Stash: if (name.Equals("stash", StringComparison.OrdinalIgnoreCase)) _batch.Add(repo, RefreshParts.Stashes, null); break;
        }
    }

    void Post(Action<ChangeBatch> add)
    {
        lock (_gate)
        {
            if (_disposed) return;
            add(_batch);
            if (!_batch.IsEmpty) _flush.Change(FlushDelay, Timeout.Infinite);
        }
    }

    void CheckSoon() { lock (_gate) if (!_disposed) _check.Change(FlushDelay, Timeout.Infinite); }

    void Flush()
    {
        ChangeBatch b;
        lock (_gate) { if (_disposed) return; b = _batch; _batch = new(); }
        if (!b.IsEmpty) _changed(b);
    }

    string Full(string path) => new VolumePath(_volume, path).Full;

    public void Dispose()
    {
        lock (_gate) _disposed = true;
        _flush.Dispose(); _check.Dispose();
        // When a check hangs on a network drive, it stops the watchers itself at its end.
        if (!_setup.TryEnter(TimeSpan.FromMilliseconds(200))) return;
        try { StopAll(); } finally { _setup.Exit(); }
    }

    void StopAll() { foreach (var w in _watchers.Values) w.Dispose(); _watchers.Clear(); }
}
