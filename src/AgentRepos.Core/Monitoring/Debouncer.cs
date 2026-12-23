namespace AgentRepos.Core.Monitoring;

/// <summary>
/// Collects changes per target. Raises a target after <paramref name="quiet"/> without a new change, or after <paramref name="longest"/>
/// under constant change. Never raises one target twice at the same time: changes that arrive meanwhile are the next event.
/// No timer runs while nothing is pending.
/// </summary>
internal sealed class Debouncer<T> : IDisposable where T : class
{
    sealed class Entry
    {
        public T? Pending;
        public long First, Last;
        public bool Running;
        /// <summary>Per volume the journal position before the oldest change, for the pending and for the running event.</summary>
        public Dictionary<string, long>? Since, RunningSince;
    }

    readonly TimeProvider _time;
    readonly TimeSpan _quiet, _longest;
    readonly Func<T, T, T> _merge;
    readonly Action<string, T> _raise;
    readonly Dictionary<string, Entry> _entries = [];
    readonly Lock _gate = new();
    readonly ITimer _timer;
    long _armedFor = long.MaxValue;
    bool _disposed;

    public Debouncer(TimeProvider time, TimeSpan quiet, TimeSpan longest, Func<T, T, T> merge, Action<string, T> raise)
    {
        (_time, _quiet, _longest, _merge, _raise) = (time, quiet, longest, merge, raise);
        _timer = time.CreateTimer(_ => Tick(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <param name="volume">Volume of the change, when it came from a journal.</param>
    /// <param name="since">Journal position before the change. -1 = the position says nothing, because everything must be compared.</param>
    public void Post(string key, T change, string? volume, long since)
    {
        lock (_gate)
        {
            if (_disposed) return;
            long now = _time.GetTimestamp();
            if (!_entries.TryGetValue(key, out var e)) _entries[key] = e = new();
            if (e.Pending is null) { e.Pending = change; e.First = now; } else e.Pending = _merge(e.Pending, change);
            e.Last = now;
            if (volume is not null) { e.Since ??= new(StringComparer.OrdinalIgnoreCase); e.Since[volume] = Math.Min(since, e.Since.GetValueOrDefault(volume, long.MaxValue)); }
            if (!e.Running) Arm(Due(e), now);
        }
    }

    /// <summary>Forgets pending changes of targets that are not wanted any more.</summary>
    public void Keep(Func<string, bool> wanted)
    {
        lock (_gate)
            foreach (var (key, e) in _entries)
                if (!wanted(key)) { e.Pending = null; e.Since = null; if (!e.Running) _entries.Remove(key); }
    }

    /// <summary>The smallest journal position before a change whose event has not returned yet, or long.MaxValue.</summary>
    public long OldestPending(string volume)
    {
        long oldest = long.MaxValue;
        lock (_gate)
            foreach (var e in _entries.Values)
            {
                if (e.Since is not null && e.Since.TryGetValue(volume, out var a)) oldest = Math.Min(oldest, a);
                if (e.RunningSince is not null && e.RunningSince.TryGetValue(volume, out var b)) oldest = Math.Min(oldest, b);
            }
        return oldest;
    }

    /// <summary>Nothing is pending and no handler runs.</summary>
    public bool IsIdle { get { lock (_gate) return _entries.Count == 0; } }
    public bool IsRunning(string key) { lock (_gate) return _entries.TryGetValue(key, out var e) && e.Running; }

    long Due(Entry e) => Math.Min(e.Last + Ticks(_quiet), e.First + Ticks(_longest));
    long Ticks(TimeSpan t) => (long)(t.TotalSeconds * _time.TimestampFrequency);

    void Arm(long due, long now)
    {
        if (due >= _armedFor) return; // the timer fires earlier and looks again
        _armedFor = due;
        // One millisecond more, so that the timer does not fire just before the time and again after it.
        _timer.Change(TimeSpan.FromMilliseconds(Math.Max(0, (due - now) * 1000.0 / _time.TimestampFrequency) + 1), Timeout.InfiniteTimeSpan);
    }

    void Tick()
    {
        List<(string Key, Entry Entry, T Change)>? run = null;
        lock (_gate)
        {
            if (_disposed) return;
            _armedFor = long.MaxValue;
            long now = _time.GetTimestamp(), next = long.MaxValue;
            foreach (var (key, e) in _entries)
            {
                if (e.Running || e.Pending is null) continue;
                long due = Due(e);
                if (due > now) { next = Math.Min(next, due); continue; }
                (run ??= []).Add((key, e, e.Pending));
                (e.Running, e.RunningSince, e.Since, e.Pending) = (true, e.Since, null, null);
            }
            if (next != long.MaxValue) Arm(next, now);
        }
        if (run is not null) foreach (var r in run) ThreadPool.UnsafeQueueUserWorkItem(Run, r, false);
    }

    void Run((string Key, Entry Entry, T Change) r)
    {
        try { _raise(r.Key, r.Change); }
        finally
        {
            lock (_gate)
            {
                (r.Entry.Running, r.Entry.RunningSince) = (false, null);
                if (r.Entry.Pending is null) { if (_entries.GetValueOrDefault(r.Key) == r.Entry) _entries.Remove(r.Key); }
                else if (!_disposed) Arm(Due(r.Entry), _time.GetTimestamp());
            }
        }
    }

    public void Dispose()
    {
        lock (_gate) { _disposed = true; _entries.Clear(); }
        _timer.Dispose();
    }
}
