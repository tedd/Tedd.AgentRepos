using AgentRepos.Core.Git;

namespace AgentRepos.Core.Monitoring;

/// <summary>Everything that one reader found in one pass, by target. Not thread safe.</summary>
internal sealed class ChangeBatch
{
    sealed class RepoPart { public RefreshParts Parts; public bool AllWorktrees; public HashSet<string>? Worktrees; }

    readonly Dictionary<string, RepoPart> _repos = [];
    readonly Dictionary<string, AgentDelta> _agents = [];

    public bool IsEmpty => _repos.Count == 0 && _agents.Count == 0;

    /// <param name="worktree">For the status part. Null = all worktrees.</param>
    public void Add(RepoNode repo, RefreshParts parts, string? worktree)
    {
        // A bare repository has no main checkout, thus no status for it.
        if (worktree is "" && !repo.HasMain) parts &= ~RefreshParts.Status;
        if (parts == RefreshParts.None) return;
        if (!_repos.TryGetValue(repo.Id, out var p)) _repos[repo.Id] = p = new();
        p.Parts |= parts;
        if ((parts & RefreshParts.Status) == 0) return;
        if (worktree is null) p.AllWorktrees = true; else (p.Worktrees ??= []).Add(worktree);
    }

    public void AddFolder(string agent, string folder)
    {
        if (!_agents.TryGetValue(agent, out var a)) _agents[agent] = a = new();
        a.AddFolder(folder);
    }

    /// <summary>Changes of this target were lost, or are not known: compare everything.</summary>
    public void AddAll(WatchRoot root)
    {
        if (root.WorktreeId is { } id) Add(root.Repo, RefreshParts.Status, id); else Add(root.Repo, RefreshParts.All, null);
    }

    public void AddAll(AgentRoot root) => _agents[root.AgentId] = AgentDelta.Everything();

    /// <summary>For lost events: full scope for every target in the map.</summary>
    public void AddAll(WatchMap map)
    {
        foreach (var r in map.Roots) Add(r.Repo, RefreshParts.All, null);
        foreach (var a in map.Agents) AddAll(a);
    }

    /// <summary>The folder of a target was deleted, renamed or moved.</summary>
    public void AddGone(WatchMap.Node node)
    {
        foreach (var r in node.Roots) Add(r.Repo, r.WorktreeId is null ? RefreshParts.All : RefreshParts.Worktrees, null);
        foreach (var a in node.Agents) AddFolder(a.AgentId, a.Folder);
    }

    /// <summary>The folder of a target was missing and exists now.</summary>
    public void AddBack(WatchMap.Node node)
    {
        foreach (var r in node.Roots) Add(r.Repo, r.WorktreeId is null ? RefreshParts.All : RefreshParts.Worktrees | RefreshParts.Status, r.WorktreeId);
        foreach (var a in node.Agents) AddFolder(a.AgentId, a.Folder);
    }

    public IEnumerable<(string RepoId, RefreshScope Scope)> Repos =>
        _repos.Select(r => (r.Key, new RefreshScope(r.Value.Parts, r.Value.AllWorktrees ? null : r.Value.Worktrees)));

    public IEnumerable<(string AgentId, AgentDelta Delta)> Agents => _agents.Select(a => (a.Key, a.Value));
}

/// <summary>Collected changes of one agent.</summary>
internal sealed class AgentDelta
{
    /// <summary>With more folders than this a full comparison is not slower.</summary>
    const int MaxFolders = 2000;
    static readonly HashSet<string> s_none = [];

    public bool Full { get; private set; }
    public HashSet<string> Folders { get; private set; } = s_none;
    public HashSet<string> Files { get; private set; } = s_none;

    public static AgentDelta Everything() => new() { Full = true };
    public static AgentDelta File(string path) => new() { Files = new(StringComparer.OrdinalIgnoreCase) { path } };

    public void AddFolder(string folder)
    {
        if (Full) return;
        if (Folders == s_none) Folders = new(StringComparer.OrdinalIgnoreCase);
        Folders.Add(folder);
        if (Folders.Count > MaxFolders) { Full = true; Folders = s_none; }
    }

    /// <summary>Changes and returns this object.</summary>
    public AgentDelta Merge(AgentDelta other)
    {
        if (other.Full) { Full = true; Folders = s_none; }
        else foreach (var f in other.Folders) AddFolder(f);
        if (other.Files.Count > 0)
        {
            if (Files == s_none) Files = new(StringComparer.OrdinalIgnoreCase);
            Files.UnionWith(other.Files);
        }
        return this;
    }
}
