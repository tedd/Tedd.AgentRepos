namespace AgentRepos.Core.Engine;

/// <summary>Waiting times of the engine. The defaults are the ones that the app uses; tests change them.</summary>
internal sealed record EngineTimes
{
    /// <summary>How often the engine looks for work that is due.</summary>
    public TimeSpan Tick { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan Save { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>Between two looks for worktree folders that are back, and at least between two searches for orphan folders.</summary>
    public TimeSpan Look { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>What could not be read is tried again after these times. The last one repeats.</summary>
    public IReadOnlyList<TimeSpan> Retry { get; init; } = [TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10)];
    /// <summary>The same for the chats of an agent. A locked file is free again soon.</summary>
    public IReadOnlyList<TimeSpan> RetrySync { get; init; } = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(5)];
    /// <summary>Time to collect new chats before they are connected to repositories.</summary>
    public TimeSpan Map { get; init; } = TimeSpan.FromSeconds(1.5);
    /// <summary>Agents that work write all the time. This is the pause after each step while the window is closed; an open window waits 4 seconds at most.</summary>
    public TimeSpan MapPause { get; init; } = TimeSpan.FromSeconds(20);
    /// <summary>Time to collect the parts of one action (branch, worktree, first commit) and to find the agent.</summary>
    public TimeSpan Notice { get; init; } = TimeSpan.FromSeconds(4);
    /// <summary>The monitor reports the changes from the closed time within this time.</summary>
    public TimeSpan CatchUp { get; init; } = TimeSpan.FromSeconds(15);
    /// <summary>The summary of the closed time does not wait longer than this for a repository that is still read.</summary>
    public TimeSpan CatchUpLimit { get; init; } = TimeSpan.FromMinutes(2);
}

/// <summary>Remembers what failed and when it is tried again: soon at first, then less often. Thread safe.</summary>
internal sealed class RetryPlan(IReadOnlyList<TimeSpan> waits)
{
    readonly Lock _lock = new();
    readonly Dictionary<string, (int Tries, DateTimeOffset Due)> _open = new(StringComparer.Ordinal);

    public bool Has(string key) { lock (_lock) return _open.ContainsKey(key); }
    public void Done(string key) { lock (_lock) _open.Remove(key); }

    public void Failed(string key, DateTimeOffset now)
    {
        lock (_lock)
        {
            int n = _open.GetValueOrDefault(key).Tries;
            _open[key] = (n + 1, now + waits[Math.Min(n, waits.Count - 1)]);
        }
    }

    public void Keep(Func<string, bool> wanted) { lock (_lock) foreach (var key in _open.Keys.Where(k => !wanted(k)).ToList()) _open.Remove(key); }

    /// <summary>Gives each due key once. Its next time comes with the next <see cref="Failed"/>.</summary>
    public List<string> TakeDue(DateTimeOffset now)
    {
        lock (_lock)
        {
            var due = _open.Where(x => x.Value.Due <= now).Select(x => x.Key).ToList();
            foreach (var key in due) _open[key] = _open[key] with { Due = DateTimeOffset.MaxValue };
            return due;
        }
    }
}
