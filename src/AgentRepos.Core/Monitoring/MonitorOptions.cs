namespace AgentRepos.Core.Monitoring;

/// <summary>Timings and limits. The defaults are the ones that the app uses; tests change them.</summary>
internal sealed record MonitorOptions
{
    /// <summary>A repository is reported after this time without a change ...</summary>
    public TimeSpan RepoQuiet { get; init; } = TimeSpan.FromMilliseconds(700);
    /// <summary>... or after this time under constant change.</summary>
    public TimeSpan RepoLongest { get; init; } = TimeSpan.FromSeconds(5);
    /// <summary>Longer than for repositories, because an active session writes all the time.</summary>
    public TimeSpan AgentQuiet { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan AgentLongest { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Time between the first journal record and the read. One read takes everything that was written meanwhile.</summary>
    public TimeSpan Coalesce { get; init; } = TimeSpan.FromMilliseconds(250);
    /// <summary>
    /// With more journal bytes than this since the last run, everything is compared instead. Measured: 1 GB takes 7 s on one core and is
    /// about one day of normal work; a status of 300 worktrees costs more.
    /// </summary>
    public long MaxCatchUp { get; init; } = 1L << 30;
    /// <summary>For new targets the journal of the last minutes is read again.</summary>
    public TimeSpan Replay { get; init; } = TimeSpan.FromMinutes(5);
    public long MaxReplay { get; init; } = 32L << 20;

    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(2);
    /// <summary>How often the file watcher looks if its folders exist.</summary>
    public TimeSpan FolderCheck { get; init; } = TimeSpan.FromSeconds(5);
    public bool UseFileWatcher { get; init; }
}
