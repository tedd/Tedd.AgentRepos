namespace AgentRepos.Core.Monitoring;

/// <summary>
/// Compares length and write time of files that an agent keeps open, and of the "-wal" file beside each. The journal has one
/// record for the first write and then nothing until the file is closed. Asks by path: a folder listing shows old values
/// for an open file, and in a full WAL only the time moves, not the length.
/// </summary>
internal sealed class FilePoller : IDisposable
{
    sealed class Entry { public (long, DateTime) File, Wal; public bool Seen; }

    readonly TimeSpan _interval;
    readonly Action<string, string> _changed;
    readonly Timer _timer;
    readonly Lock _gate = new();
    Dictionary<(string Agent, string Path), Entry> _files = [];
    bool _disposed;

    /// <param name="changed">Gets the agent id and the path as given in <see cref="SetFiles"/>, also when only the WAL changed.</param>
    public FilePoller(TimeSpan interval, Action<string, string> changed)
    {
        (_interval, _changed) = (interval, changed);
        _timer = new(_ => Poll());
    }

    /// <summary>Keeps what is known about files that were in the list before. A new file is reported once, because it could have changed while the app was closed.</summary>
    public void SetFiles(IEnumerable<(string Agent, string Path)> files)
    {
        lock (_gate)
        {
            if (_disposed) return;
            var next = new Dictionary<(string, string), Entry>();
            foreach (var f in files) next[f] = _files.GetValueOrDefault(f) ?? new();
            _files = next;
            _timer.Change(next.Count == 0 ? Timeout.InfiniteTimeSpan : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        }
    }

    void Poll()
    {
        Dictionary<(string Agent, string Path), Entry> files;
        lock (_gate) files = _files;
        foreach (var (key, e) in files)
        {
            var now = (Stat(key.Path), Stat(key.Path + "-wal"));
            bool changed;
            lock (e) // a poll that SetFiles started can overlap with a slow one
            {
                changed = e.Seen ? now != (e.File, e.Wal) : now != default;
                (e.File, e.Wal, e.Seen) = (now.Item1, now.Item2, true);
            }
            if (changed) _changed(key.Agent, key.Path);
        }
        lock (_gate) if (!_disposed && _files.Count > 0) _timer.Change(_interval, Timeout.InfiniteTimeSpan);
    }

    /// <summary>A missing and an empty file are the same: a read-only open of a database can create an empty WAL.</summary>
    static (long Length, DateTime Written) Stat(string path)
    {
        try { var f = new FileInfo(path); return f.Exists && f.Length > 0 ? (f.Length, f.LastWriteTimeUtc) : default; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return default; }
    }

    public void Dispose()
    {
        lock (_gate) _disposed = true;
        _timer.Dispose();
    }
}
