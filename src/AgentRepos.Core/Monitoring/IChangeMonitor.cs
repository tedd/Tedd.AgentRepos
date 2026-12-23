using AgentRepos.Core.Model;
using AgentRepos.Core.Git;

namespace AgentRepos.Core.Monitoring;

/// <param name="Worktrees">Admin id (empty = main checkout) and path of every worktree whose folder exists.</param>
/// <param name="Ignored">Folders that git ignores with all their content, relative to the worktree and with '/', from <see cref="Model.WorkingState.IgnoredFolders"/>.</param>
public sealed record RepoTarget(string RepoId, string CommonDir, IReadOnlyList<(string Id, string Path)> Worktrees, IReadOnlyList<(string WorktreeId, string Folder)> Ignored);

public sealed record AgentTarget(string AgentId, IReadOnlyList<AgentWatch> Watches, IReadOnlyList<string> PolledFiles);

public sealed record MonitorTargets(IReadOnlyList<RepoTarget> Repos, IReadOnlyList<AgentTarget> Agents);

/// <summary>Raised after the debounce time. <paramref name="Scope"/> has everything that changed since the last event.</summary>
public sealed record RepoChange(string RepoId, RefreshScope Scope);

/// <param name="Full">Events were lost or the app was closed for long: compare everything.</param>
public sealed record AgentChange(string AgentId, bool Full, IReadOnlyCollection<string> Folders, IReadOnlyCollection<string> Files);

/// <param name="Method">"Change journal" or "File watcher".</param>
public sealed record VolumeStatus(string Volume, string Method, string? Problem);

/// <summary>
/// Folder names whose content git usually ignores. Where git status says that it does, changes below them are dropped before any git process starts.
/// Without this proof such a folder is watched like all others, because it can hold the work of an agent.
/// </summary>
public static class NoiseFolders
{
    public static readonly IReadOnlyList<string> Default = ["node_modules", "bin", "obj", ".vs", ".idea", "__pycache__", ".pytest_cache", ".mypy_cache", ".venv", "venv", ".gradle", ".next", ".nuxt", ".turbo", ".cache", "TestResults", "BenchmarkDotNet.Artifacts"];
    static readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> s_names = new HashSet<string>(Default, StringComparer.OrdinalIgnoreCase).GetAlternateLookup<ReadOnlySpan<char>>();

    /// <summary>One of the folders in the path has such a name.</summary>
    internal static bool IsIn(ReadOnlySpan<char> path, char separator)
    {
        foreach (var part in path.Split(separator)) if (s_names.Contains(path[part])) return true;
        return false;
    }
}

/// <summary>Keeps the journal position of each volume between two runs of the app.</summary>
public interface IMonitorState
{
    string? Load(string volume);
    void Save(string volume, string position);
}

/// <summary>
/// Tells which repositories and agents changed. Uses one USN journal reader per volume, which needs no elevation,
/// and a FileSystemWatcher where a volume has no journal. Does not read file contents and holds no handles on user folders.
/// </summary>
public interface IChangeMonitor : IAsyncDisposable
{
    event Action<RepoChange>? RepoChanged;
    event Action<AgentChange>? AgentChanged;
    IReadOnlyList<VolumeStatus> Status { get; }
    /// <summary>
    /// Starts, or replaces the targets while it runs. Changes from the time when the app was closed are reported
    /// when the saved position is still valid; else a change with full scope is raised for each target on the volume.
    /// </summary>
    Task SetTargetsAsync(MonitorTargets targets, CancellationToken ct);
    /// <summary>Saves the positions. Call it only when all reported changes are processed.</summary>
    void SavePositions();
}
