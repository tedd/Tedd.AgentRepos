using AgentRepos.Core.Git;

namespace AgentRepos.Core.Monitoring;

/// <summary>What a folder is, seen from the target that owns it.</summary>
internal enum DirKind : byte
{
    /// <summary>Objects, logs, hooks, build folders that git ignores: changes mean nothing, also in all subfolders.</summary>
    Quiet,
    /// <summary>&lt;common&gt;/logs: means nothing itself, but logs/refs has the log of the stash.</summary>
    Logs,
    /// <summary>A folder in a worktree.</summary>
    Files,
    /// <summary>The common git folder itself: HEAD, index, packed-refs, config and lock files.</summary>
    GitTop,
    /// <summary>&lt;common&gt;/refs and &lt;common&gt;/logs/refs: the only file in them is "stash".</summary>
    Stash,
    /// <summary>refs/heads, refs/remotes, refs/tags and below.</summary>
    Refs,
    /// <summary>&lt;common&gt;/reftable: branches, HEAD and stash in one place.</summary>
    RefTable,
    /// <summary>&lt;common&gt;/worktrees: a worktree was added or removed.</summary>
    WorktreeList,
    /// <summary>&lt;common&gt;/worktrees/&lt;id&gt;: HEAD, index, locked, gitdir and lock files of one worktree.</summary>
    WorktreeAdmin,
    /// <summary>&lt;common&gt;/worktrees/&lt;id&gt;/reftable: HEAD of one worktree.</summary>
    WorktreeRefTable,
    /// <summary>
    /// The git folder of a submodule or of another repository in a worktree, and its refs. A commit, a push or a stash there changes no file of the worktree.
    /// The name of a submodule can have more than one part, so the folder itself cannot be told from the folders above it.
    /// </summary>
    Module,
    Count
}

/// <summary>The parts of a repository target that all its folders share.</summary>
internal sealed class RepoNode(RepoTarget target)
{
    readonly Dictionary<string, string> _ids = Ids(target);
    static readonly HashSet<string> s_none = [];
    readonly Dictionary<string, HashSet<string>> _ignored = target.Ignored.GroupBy(i => i.WorktreeId, i => '\\' + i.Folder.Replace('/', '\\')).ToDictionary(g => g.Key, g => g.ToHashSet(StringComparer.OrdinalIgnoreCase));

    public string Id => target.RepoId;
    public bool HasMain => _ids.ContainsKey("");
    /// <summary>Folders in this worktree that git ignores, as "\a\b".</summary>
    public HashSet<string> IgnoredIn(string worktree) => _ignored.GetValueOrDefault(worktree, s_none);
    /// <summary>The id as the target spells it. A folder that is not in the target yet keeps its own name.</summary>
    public string WorktreeId(string adminFolder) => _ids.GetValueOrDefault(adminFolder, adminFolder);
    public IEnumerable<string> LinkedIds => _ids.Values.Where(id => id.Length > 0);

    static Dictionary<string, string> Ids(RepoTarget t)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, _) in t.Worktrees) d[id] = id;
        return d;
    }
}

/// <param name="Path">Relative to the volume, see <see cref="VolumePath.Relative"/>.</param>
/// <param name="WorktreeId">Null = this is the common git folder.</param>
internal sealed record WatchRoot(string Path, RepoNode Repo, string? WorktreeId)
{
    public string Key => "r|" + Repo.Id + "|" + WorktreeId + (WorktreeId is null ? "|git|" : "||") + Path.ToUpperInvariant();
}

/// <param name="Folder">The folder as the agent reader spells it. Changes are reported in this spelling.</param>
internal sealed record AgentRoot(string Path, string AgentId, string Folder, bool Recursive)
{
    public string Key => "a|" + AgentId + "|" + Recursive + "|" + Folder + "|" + Path.ToUpperInvariant();
}

internal readonly record struct DirHit(WatchRoot Root, DirKind Kind, string? AdminId);
internal readonly record struct AgentHit(AgentRoot Root, string Folder);

/// <summary>The meaning of one folder. Cached by folder id, thus shared between folders where possible.</summary>
internal sealed class DirClass(DirHit[] hits, AgentHit[] agents, bool rootsBelow, bool underRoot, bool inherits)
{
    /// <summary>No target has this folder.</summary>
    public static readonly DirClass Outside = new([], [], false, false, true);
    /// <summary>In a target, but nothing in it matters.</summary>
    public static readonly DirClass Quiet = new([], [], false, true, true);
    /// <summary>Deleted, or access denied. Its path is not known, so nothing is known about folders that were in it.</summary>
    public static readonly DirClass Unknown = new([], [], false, false, false);

    public DirHit[] Hits => hits;
    public AgentHit[] Agents => agents;
    /// <summary>A watched root is somewhere below: when a folder in here is renamed, that root can disappear.</summary>
    public bool RootsBelow => rootsBelow;
    public bool UnderRoot => underRoot;
    /// <summary>All subfolders have the same class. New folders in it need no lookup.</summary>
    public bool Inherits => inherits;
    public bool IsSilent => hits.Length == 0 && agents.Length == 0;
}

/// <summary>Immutable map from a folder path on one volume to what a change in that folder means.</summary>
internal sealed class WatchMap
{
    /// <summary>All targets with the same folder.</summary>
    internal sealed class Node(string path)
    {
        internal readonly DirClass?[] Shared = new DirClass?[(int)DirKind.Count];
        public string Path => path;
        public List<WatchRoot> Roots { get; } = [];
        public List<AgentRoot> Agents { get; } = [];
    }

    public static readonly WatchMap Empty = new([], []);

    readonly Dictionary<string, WatchRoot> _roots = [];
    readonly HashSet<string> _agents = [];
    readonly Dictionary<string, Node> _nodes = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> _above = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, Node>.AlternateLookup<ReadOnlySpan<char>> _byPath;
    readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> _isAbove;

    public WatchMap(IEnumerable<WatchRoot> roots, IEnumerable<AgentRoot> agents)
    {
        foreach (var r in roots) if (_roots.TryAdd(r.Key, r)) { NodeFor(r.Path).Roots.Add(r); Roots.Add(r); }
        foreach (var a in agents) if (_agents.Add(a.Key)) { NodeFor(a.Path).Agents.Add(a); Agents.Add(a); }
        _byPath = _nodes.GetAlternateLookup<ReadOnlySpan<char>>();
        _isAbove = _above.GetAlternateLookup<ReadOnlySpan<char>>();
    }

    public List<WatchRoot> Roots { get; } = [];
    public List<AgentRoot> Agents { get; } = [];
    public IReadOnlyCollection<Node> Nodes => _nodes.Values;

    /// <summary>False: changes in this root were dropped until now, because it is new, or because git does not ignore one of its folders any more.</summary>
    public bool Reported(WatchRoot r) => _roots.TryGetValue(r.Key, out var old) && (r.WorktreeId is null || old.Repo.IgnoredIn(r.WorktreeId).IsSubsetOf(r.Repo.IgnoredIn(r.WorktreeId)));
    public bool Reported(AgentRoot a) => _agents.Contains(a.Key);

    public bool SameAs(WatchMap other) => _roots.Count == other._roots.Count && Roots.All(r => other.Reported(r) && Reported(other._roots[r.Key])) && _agents.SetEquals(other._agents) && LinkedIds().SetEquals(other.LinkedIds());
    HashSet<string> LinkedIds() => [.. Roots.Where(r => r.WorktreeId is null).SelectMany(r => r.Repo.LinkedIds.Append(r.Repo.HasMain ? "+" : "-"), (r, id) => r.Repo.Id + "|" + id)];

    Node NodeFor(string path)
    {
        if (_nodes.TryGetValue(path, out var n)) return n;
        for (int cut = path.LastIndexOf('\\'); cut >= 0; cut = cut == 0 ? -1 : path.LastIndexOf('\\', cut - 1))
            if (!_above.Add(path[..cut])) break;
        return _nodes[path] = new(path);
    }

    public bool IsRoot(string path) => _nodes.ContainsKey(path);

    /// <summary>A target has exactly this folder, or a folder below it.</summary>
    public bool IsRootOrAbove(ReadOnlySpan<char> path) => _byPath.ContainsKey(path) || _isAbove.Contains(path);

    /// <summary>Classifies a folder. The longest matching root wins, so worktrees in worktrees work. Agents see it independent of repositories.</summary>
    public DirClass Classify(ReadOnlySpan<char> dir)
    {
        dir = dir.TrimEnd('\\');
        Node? owner = null; int ownerLength = 0; List<AgentHit>? agents = null;
        for (var p = dir; ;)
        {
            if (_byPath.TryGetValue(p, out var node))
            {
                if (owner is null && node.Roots.Count > 0) { owner = node; ownerLength = p.Length; }
                foreach (var a in node.Agents)
                    if ((a.Recursive || p.Length == dir.Length) && (agents is null || !agents.Exists(x => x.Root.AgentId == a.AgentId)))
                        (agents ??= []).Add(new(a, p.Length == dir.Length ? a.Folder : string.Concat(a.Folder.AsSpan().TrimEnd('\\'), dir[p.Length..])));
            }
            if (p.Length == 0) break;
            int cut = p.LastIndexOf('\\');
            p = cut < 0 ? default : p[..cut];
        }
        bool below = _isAbove.Contains(dir);
        if (owner is null) return agents is null ? below ? new([], [], true, false, false) : DirClass.Outside : new([], [.. agents], below, false, false);

        var rest = dir[ownerLength..];
        if (owner.Roots.Count == 1 && agents is null && !below)
        {
            var root = owner.Roots[0];
            var kind = KindOf(root, rest, out var admin);
            if (kind == DirKind.Quiet) return DirClass.Quiet;
            if (admin is not null) return new([new(root, kind, admin)], [], false, true, false);
            return owner.Shared[(int)kind] ??= new(kind == DirKind.Logs ? [] : [new(root, kind, null)], [], false, true, false);
        }
        var hits = new List<DirHit>(owner.Roots.Count); bool quiet = agents is null && !below;
        foreach (var root in owner.Roots)
        {
            var kind = KindOf(root, rest, out var admin);
            quiet &= kind == DirKind.Quiet;
            if (kind is not (DirKind.Quiet or DirKind.Logs)) hits.Add(new(root, kind, admin));
        }
        return quiet ? DirClass.Quiet : new([.. hits], agents is null ? [] : [.. agents], below, true, false);
    }

    /// <param name="rest">"" or "\a\b", relative to the root.</param>
    static DirKind KindOf(WatchRoot root, ReadOnlySpan<char> rest, out string? admin)
    {
        admin = null;
        if (root.WorktreeId is not null)
        {
            // Other ignored folders can hold work, and "git worktree remove" deletes it. The list of these is a part of the status.
            var ignored = root.Repo.IgnoredIn(root.WorktreeId);
            if (ignored.Count > 0 && NoiseFolders.IsIn(rest, '\\'))
            {
                var at = ignored.GetAlternateLookup<ReadOnlySpan<char>>();
                for (var p = rest; p.Length > 0; p = p[..p.LastIndexOf('\\')]) if (at.Contains(p)) return DirKind.Quiet;
            }
            while (rest.Length > 0) if (Is(Next(ref rest), ".git")) return ModuleKind(rest);
            return DirKind.Files;
        }
        if (rest.Length == 0) return DirKind.GitTop;
        var top = Next(ref rest);
        if (Is(top, "refs"))
        {
            if (rest.Length == 0) return DirKind.Stash;
            // refs/codex and refs/air-checkpoints change with every step of an agent. Nobody shows them as branches.
            var space = Next(ref rest);
            return Is(space, "heads") || Is(space, "remotes") || Is(space, "tags") ? DirKind.Refs : DirKind.Quiet;
        }
        if (Is(top, "logs")) return rest.Length == 0 ? DirKind.Logs : Is(Next(ref rest), "refs") && rest.Length == 0 ? DirKind.Stash : DirKind.Quiet;
        if (Is(top, "reftable")) return DirKind.RefTable;
        if (Is(top, "modules")) return ModuleKind(rest);
        if (!Is(top, "worktrees")) return DirKind.Quiet;
        if (rest.Length == 0) return DirKind.WorktreeList;
        var id = Next(ref rest);
        var kind = DirKind.WorktreeAdmin;
        if (rest.Length > 0) { var sub = Next(ref rest); kind = Is(sub, "reftable") ? DirKind.WorktreeRefTable : Is(sub, "modules") ? ModuleKind(rest) : DirKind.Quiet; }
        if (kind != DirKind.Quiet) admin = id.ToString();
        return kind;
    }

    static DirKind ModuleKind(ReadOnlySpan<char> rest)
    {
        while (rest.Length > 0)
        {
            var seg = Next(ref rest);
            if (Is(seg, "objects") || Is(seg, "logs") || Is(seg, "lfs") || Is(seg, "worktrees")) return DirKind.Quiet;
            if (Is(seg, "refs")) return rest.Length == 0 || Next(ref rest) is var space && (Is(space, "heads") || Is(space, "remotes")) ? DirKind.Module : DirKind.Quiet;
        }
        return DirKind.Module;
    }

    static ReadOnlySpan<char> Next(ref ReadOnlySpan<char> rest)
    {
        rest = rest[1..];
        int e = rest.IndexOf('\\');
        var seg = e < 0 ? rest : rest[..e];
        rest = e < 0 ? default : rest[e..];
        return seg;
    }

    static bool Is(ReadOnlySpan<char> a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);
}
