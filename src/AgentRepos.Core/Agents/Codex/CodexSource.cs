using AgentRepos.Core.Model;

namespace AgentRepos.Core.Agents.Codex;

/// <summary>Reads the conversations of the Codex CLI and the Codex app from "%USERPROFILE%\.codex".</summary>
public sealed class CodexSource : IAgentSource
{
    static readonly TimeSpan IdleLimit = TimeSpan.FromMinutes(10), BusyLimit = TimeSpan.FromMinutes(45), RecentLimit = TimeSpan.FromHours(24);

    readonly CodexHome _home;
    readonly Func<bool> _ownerRunning;
    readonly TimeProvider _time;
    readonly SemaphoreSlim _gate = new(1, 1);
    /// <summary>Main threads with a change in the last day, from the last sync.</summary>
    volatile IReadOnlyDictionary<string, ThreadRow> _recent = new Dictionary<string, ThreadRow>();

    public CodexSource(AgentPaths paths) : this(paths, static () => ForeignDb.IsProcessRunning("codex") || ForeignDb.IsProcessRunning("ChatGPT"), TimeProvider.System) { }

    internal CodexSource(AgentPaths paths, Func<bool> ownerRunning, TimeProvider time)
    {
        _home = new(paths);
        _ownerRunning = ownerRunning;
        _time = time;
    }

    public string AgentId => AgentIds.Codex;

    public AgentProbe Probe() =>
        !Directory.Exists(_home.Root) ? new(false, "No folder " + _home.Root)
        : _home.StateDb is null ? new(false, "No thread list (state_*.sqlite) in " + _home.Root)
        : new(true, _home.Root);

    public IReadOnlyList<AgentWatch> Watches => [new(_home.Sessions, true), new(_home.ArchivedSessions, false)];

    /// <summary>The databases with their logs. A change in the thread list, for example a new name, does not touch a rollout file.</summary>
    public IReadOnlyList<string> PolledFiles =>
        [.. new[] { _home.StateDb, _home.HistoryDb }.OfType<string>().SelectMany(f => (string[])[f, f + "-wal"])];

    /// <summary>Throws <see cref="IOException"/> or SqliteException when the thread list cannot be read. All records that were written before stay valid.</summary>
    public async Task SyncAsync(IAgentIndex index, SyncRequest request, IProgress<SyncProgress>? progress, CancellationToken ct)
    {
        if (!request.Full && !IsMine(request.ChangedFiles) && !IsMine(request.ChangedFolders)) return;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await Task.Run(() =>
            {
                if (_home.StateDb is not { } state) return;
                new CodexSync(_home, state, _home.HistoryDb, index, _ownerRunning(), progress).Run(request.Full, rows =>
                {
                    long since = (_time.GetUtcNow() - RecentLimit).ToUnixTimeMilliseconds();
                    _recent = _recent.Values.Concat(rows).Where(r => r.Kind == ThreadKind.Main && r.UpdatedMs >= since).GroupBy(r => r.Id).ToDictionary(g => g.Key, g => g.Last());
                }, ct);
            }, ct).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    bool IsMine(IReadOnlyCollection<string> paths)
    {
        var root = PathNorm.Key(_home.Root);
        return paths.Any(p => PathNorm.IsUnder(PathNorm.Key(p), root));
    }

    /// <summary>
    /// Looks only at the files of the threads that the last sync found, not at the databases. A turn without an end is "busy" until
    /// its file is silent for a long time, because a build can run for many minutes and an aborted process leaves no mark.
    /// </summary>
    public IReadOnlyList<LiveSession> GetLiveSessions()
    {
        var l = new List<LiveSession>();
        var now = _time.GetUtcNow();
        foreach (var r in _recent.Values)
            try
            {
                if (!File.Exists(r.RolloutPath)) continue;
                DateTimeOffset written;
                // The folder entry has an old time while the file is open for writing. The handle has the right one.
                using (var h = File.OpenHandle(r.RolloutPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) written = File.GetLastWriteTimeUtc(h);
                var age = now - written;
                if (age > BusyLimit) continue;
                bool busy = CodexRollout.IsTurnOpen(r.RolloutPath);
                if (busy || age <= IdleLimit) l.Add(new(AgentIds.Codex, r.Id, r.Title, r.Folder.Length > 0 ? r.Folder : null, busy, written));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        return l.Count > 0 && _ownerRunning() ? [.. l.OrderByDescending(x => x.UpdatedAt)] : [];
    }
}
