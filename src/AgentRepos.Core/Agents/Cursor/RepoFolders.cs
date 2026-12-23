using System.Collections.Concurrent;
using System.Text.Json;
using AgentRepos.Core.Model;

namespace AgentRepos.Core.Agents.Cursor;

/// <summary>
/// Finds the repository or worktree of a path. Most Cursor windows show several repositories, so the window does not tell
/// where a chat worked. Only looks if a ".git" entry exists; reads nothing. Thread safe.
/// </summary>
internal sealed class RepoFolders
{
    readonly ConcurrentDictionary<string, string?> _root = new(StringComparer.OrdinalIgnoreCase);
    readonly ConcurrentDictionary<char, bool> _drives = new();
    readonly ConcurrentDictionary<string, IReadOnlyList<string>> _workspaces = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="folder">Windows spelling from <see cref="PathNorm.Native"/>.</param>
    public string? RootOf(string folder)
    {
        if (folder.Length < 4 || folder[1] != ':' || !_drives.GetOrAdd(folder[0], IsLocal)) return null;
        if (_root.TryGetValue(folder, out var known)) return known;
        string? root;
        try { root = Path.Exists(folder + "\\.git") ? folder : Path.GetDirectoryName(folder) is { } up ? RootOf(up) : null; }
        catch (Exception e) when (e is ArgumentException or IOException) { root = null; }
        return _root[folder] = root;
    }

    // A path on a network drive that is away blocks for seconds.
    static bool IsLocal(char letter)
    {
        try { return new DriveInfo(letter.ToString()).DriveType is DriveType.Fixed or DriveType.Ram; }
        catch (ArgumentException) { return false; }
    }

    /// <summary>Folders of a ".code-workspace" file. Empty when the file is gone.</summary>
    public IReadOnlyList<string> WorkspaceFolders(string file) => _workspaces.GetOrAdd(file, static f =>
    {
        try
        {
            if (f.Length < 3 || !IsLocal(f[0]) || !File.Exists(f)) return [];
            using var s = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var d = JsonDocument.Parse(s, new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            var l = new List<string>();
            if (d.RootElement.ValueKind == JsonValueKind.Object && d.RootElement.TryGetProperty("folders", out var folders) && folders.ValueKind == JsonValueKind.Array)
                foreach (var x in folders.EnumerateArray())
                    if (x.ValueKind == JsonValueKind.Object && x.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String && p.GetString() is { Length: > 0 } path)
                        if (PathNorm.Native(PathNorm.Key(path).Length > 0 ? path : Path.GetDirectoryName(f) + "/" + path) is { Length: > 0 } n) l.Add(n);
            return l;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException || CursorJson.IsDamage(e)) { return []; }
    });
}

/// <summary>
/// Sums the path uses of one chat, so that the index gets one record per file, and finds the repository with the most use.
/// </summary>
internal sealed class PathTally(RepoFolders repos)
{
    public const int EditWeight = 10, ShellWeight = 5, ReadWeight = 1;
    const int KeptRoots = 6;
    readonly Dictionary<(PathUse, string), (string Path, DateTimeOffset? First, DateTimeOffset? Last, int Count)> _uses = [];
    readonly Dictionary<string, int> _weights = new(StringComparer.OrdinalIgnoreCase);

    public bool Has(PathUse use, string path) => _uses.ContainsKey((use, PathNorm.Key(path)));

    public void Touch(PathUse use, string path, DateTimeOffset? at)
    {
        if (PathNorm.Key(path) is not { Length: > 0 } key) return;
        if (_uses.TryGetValue((use, key), out var u))
            _uses[(use, key)] = (u.Path, Min(u.First, at), Max(u.Last, at), u.Count + 1);
        else _uses[(use, key)] = (path, at, at, 1);
    }

    /// <summary>Counts for the repository that has the path. <paramref name="fallback"/> are folders to use when no ".git" exists any more.</summary>
    public void Weigh(string? path, int weight, bool isFile, IReadOnlyList<string> fallback)
    {
        if (PathNorm.Native(path) is not { Length: > 3 } native) return;
        var root = repos.RootOf(isFile ? Path.GetDirectoryName(native) ?? native : native);
        if (root is null && fallback.Count > 0)
        {
            var key = PathNorm.Key(native);
            root = fallback.Where(f => PathNorm.IsUnder(key, PathNorm.Key(f))).MaxBy(f => f.Length);
        }
        if (root is not null) AddWeight(root, weight);
    }

    public void AddWeight(string root, int weight) => _weights[root] = _weights.GetValueOrDefault(root) + weight;

    public string? BestRoot => _weights.Count == 0 ? null : _weights.OrderByDescending(x => x.Value).ThenBy(x => x.Key, StringComparer.OrdinalIgnoreCase).First().Key;

    /// <summary>For the cursor, so that a later part of the chat continues with the same sums.</summary>
    public IEnumerable<KeyValuePair<string, int>> TopRoots => _weights.OrderByDescending(x => x.Value).Take(KeptRoots);

    public void Flush(ImportBatch b, string id)
    {
        foreach (var ((use, _), u) in _uses) b.Paths.Add(new(id, u.Path, use, u.First, u.Last, u.Count));
        _uses.Clear();
    }

    public static DateTimeOffset? Min(DateTimeOffset? a, DateTimeOffset? b) => a is null ? b : b is null || a < b ? a : b;
    public static DateTimeOffset? Max(DateTimeOffset? a, DateTimeOffset? b) => a is null ? b : b is null || a > b ? a : b;
}
