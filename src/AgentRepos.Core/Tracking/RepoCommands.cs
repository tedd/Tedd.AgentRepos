using System.Text.RegularExpressions;
using AgentRepos.Core.Model;

namespace AgentRepos.Core.Tracking;

/// <summary>Where a command ran, seen from one repository.</summary>
internal enum Place
{
    /// <summary>In another folder. Its names must not be used: two repositories often have a branch with the same name.</summary>
    Elsewhere,
    /// <summary>The agent did not record the folder, or it is a folder above the repository.</summary>
    Unknown,
    Here
}

/// <summary>The folders of one repository: main checkout, worktrees, and worktrees that are deleted now.</summary>
internal sealed class RepoFolders
{
    readonly Dictionary<string, string?> _roots = new(StringComparer.Ordinal);
    readonly HashSet<string> _above = new(StringComparer.Ordinal);

    public RepoFolders(RepoSnapshot s)
    {
        Add(PathNorm.Key(s.Path), "");
        foreach (var w in s.Worktrees) Add(PathNorm.Key(w.Path), w.Id);
        void Add(string key, string id)
        {
            if (key.Length == 0) return;
            _roots.TryAdd(key, id);
            for (var k = Parent(key); k is not null; k = Parent(k)) if (!_above.Add(k)) break;
        }
    }

    public void AddFormer(string key) { if (key.Length > 0 && !_above.Contains(key)) _roots.TryAdd(key, null); }

    /// <summary>The longest root that has the folder. Id is null for a worktree that is deleted now.</summary>
    public bool TryRoot(string? key, out string? id)
    {
        for (; !string.IsNullOrEmpty(key); key = Parent(key)) if (_roots.TryGetValue(key, out id)) return true;
        id = null;
        return false;
    }

    /// <summary>A root goes first: a worktree can be inside the main checkout, so the main checkout is also "above".</summary>
    public Place PlaceOf(string? folderKey) =>
        string.IsNullOrEmpty(folderKey) ? Place.Unknown : TryRoot(folderKey, out _) ? Place.Here : _above.Contains(folderKey) ? Place.Unknown : Place.Elsewhere;

    static string? Parent(string key) { int i = key.LastIndexOf('/'); return i > 0 && key[i - 1] != '/' ? key[..i] : null; }
}

/// <summary>A command of an agent with its time window in Unix milliseconds.</summary>
internal sealed partial class TimedAction
{
    /// <summary>A longer window is not the time of one command. Cursor has only the times of the whole chat.</summary>
    public const long MaxWindow = 30 * 60_000;
    const long Slack = 2000;

    public readonly GitActionRow Row;
    public readonly Place Place;
    /// <summary>Id of the worktree where the command ran. Null when it is not one of the present worktrees.</summary>
    public readonly string? WorktreeId;
    /// <summary>"git -C $dir": the command ran in this repository, but perhaps in another one of its folders.</summary>
    public readonly bool IsFolderUnsure;
    public readonly long? Start;
    public readonly long End;

    public TimedAction(GitActionRow row, RepoFolders folders)
    {
        Row = row;
        Place = folders.PlaceOf(row.FolderKey);
        // "git -C $repo": the reader has stored the folder of the session, but the command ran in another one.
        IsFolderUnsure = Place != Place.Unknown && VariableFolder().IsMatch(row.Command);
        if (Place == Place.Here) folders.TryRoot(row.FolderKey, out WorktreeId);
        else if (IsFolderUnsure) Place = Place.Unknown;
        // The path of a "worktree add" also tells the repository. A path with a variable was replaced by the folder.
        if (Place != Place.Here && row is { Verb: GitVerb.WorktreeAdd, IsDynamic: false, PathKey: { } p } && folders.TryRoot(p, out _)) Place = Place.Here;
        Start = row.StartedAt?.ToUnixTimeMilliseconds();
        // No agent waits longer than 10 minutes for a command. Antigravity never records the end.
        End = Math.Max(Start ?? 0, row.EndedAt?.ToUnixTimeMilliseconds() ?? (Start ?? 0) + (row.Agent == AgentIds.Antigravity ? 60_000 : 600_000));
    }

    [GeneratedRegex("""\s-C[\s,]+["']?[^\s"']*(?:\$|\{\{)""")] private static partial Regex VariableFolder();

    public bool IsLong => End - Start > MaxWindow;
    /// <summary>git writes whole seconds, so 2 seconds are added at both ends.</summary>
    public bool Spans(long t) => Start is { } s && s - Slack <= t && t <= End + Slack;
    /// <summary>A command that failed or that the user refused made nothing, unless git itself printed the new name.</summary>
    public bool CanCreate => Row.Verb is GitVerb.BranchCreate or GitVerb.WorktreeAdd && (Row.Succeeded != false || Row.Confirmed);
    /// <summary>The path as written. Null when it has a variable.</summary>
    public string? LiteralPath => Row.IsDynamic ? null : Row.PathKey;
    /// <summary>The branch name as written. Null when it has a variable. A literal name can occur together with a variable path.</summary>
    public string? LiteralBranch => Row.Branch is { Length: > 0 } b && !(Row.IsDynamic && (b.Contains('$') || b.Contains("{{") || b.Contains('%'))) ? b : null;
}

/// <summary>Fast lookup in all commands that create or delete a branch or worktree.</summary>
internal sealed class RepoCommands
{
    readonly Dictionary<string, List<TimedAction>> _byBranch = new(StringComparer.Ordinal), _byPath = new(StringComparer.Ordinal);
    readonly List<TimedAction> _unnamedBranch = [], _unnamedWorktree = [];

    public RepoFolders Folders { get; }

    /// <param name="sorted">All commands, sorted by start.</param>
    public RepoCommands(RepoSnapshot snapshot, List<GitActionRow> sorted, IReadOnlyList<AgentWorktreeRow> worktrees)
    {
        Folders = new(snapshot);
        foreach (var w in worktrees) if (Folders.TryRoot(w.RepoPathKey, out _)) Folders.AddFormer(w.PathKey);
        // In time order, because a command can run in a worktree that an earlier command made.
        foreach (var a in sorted)
            if (a is { Verb: GitVerb.WorktreeAdd, IsDynamic: false, PathKey: { } p } && a.Succeeded != false && Folders.TryRoot(a.FolderKey, out _)) Folders.AddFormer(p);
        foreach (var row in sorted)
        {
            var a = new TimedAction(row, Folders);
            if (a.LiteralBranch is { } b) Add(_byBranch, b, a);
            if (row.Verb is GitVerb.WorktreeAdd or GitVerb.WorktreeRemove && a.LiteralPath is { } p) Add(_byPath, p, a);
            if (a.Start is null || a.IsLong || !a.CanCreate) continue;
            // A command that names another branch or folder is explained. Only a command without a literal name can have made an item that no command names.
            if (a.LiteralBranch is null && (row.Verb == GitVerb.BranchCreate || a.LiteralPath is null)) _unnamedBranch.Add(a);
            if (row.Verb == GitVerb.WorktreeAdd && a.LiteralPath is null) _unnamedWorktree.Add(a);
        }
        static void Add(Dictionary<string, List<TimedAction>> d, string key, TimedAction a) { if (!d.TryGetValue(key, out var l)) d[key] = l = []; l.Add(a); }
    }

    public IReadOnlyList<TimedAction> NamingBranch(string name) => _byBranch.TryGetValue(name, out var l) ? l : [];
    public IReadOnlyList<TimedAction> NamingPath(string key) => _byPath.TryGetValue(key, out var l) ? l : [];

    /// <summary>The command without a literal name that ran at a time. The same repository goes first, then the last start.</summary>
    public TimedAction? Unnamed(long t, bool worktree)
    {
        var l = worktree ? _unnamedWorktree : _unnamedBranch;
        TimedAction? best = null;
        for (int i = FirstAfter(l, t + 2000) - 1; i >= 0 && l[i].Start >= t - TimedAction.MaxWindow - 2000; i--)
            if (l[i].Spans(t) && (best is null || l[i].Place == Place.Here && best.Place != Place.Here)) best = l[i];
        return best;
    }

    /// <summary>Index of the first action that starts after a time. The list is sorted by start.</summary>
    internal static int FirstAfter(List<TimedAction> l, long t)
    {
        int lo = 0, hi = l.Count;
        while (lo < hi) { int m = (lo + hi) / 2; if (l[m].Start <= t) lo = m + 1; else hi = m; }
        return lo;
    }
}
