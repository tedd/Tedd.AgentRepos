using System.Collections.Concurrent;
using AgentRepos.Core.Model;

namespace AgentRepos.Core.Git;

public sealed partial class RepoReader
{
    static readonly HashSet<string> NeverSearched = new(StringComparer.OrdinalIgnoreCase) { ".git", "node_modules", "$RECYCLE.BIN", "System Volume Information" };
    static readonly EnumerationOptions Folders = new() { IgnoreInaccessible = true, AttributesToSkip = 0 };

    /// <summary>Depth 0 is the folder itself. Works level by level, with some folders of a level at the same time.</summary>
    public Task<IReadOnlyList<string>> FindRepositoriesAsync(string folder, int maxDepth, CancellationToken ct) => Task.Run<IReadOnlyList<string>>(() =>
    {
        var root = PathNorm.Native(folder);
        if (root.Length == 0 || !Directory.Exists(root)) return [];
        var found = new ConcurrentBag<string>();
        IReadOnlyCollection<string> level = [root];
        for (int depth = 0; depth <= maxDepth && level.Count > 0; depth++)
        {
            var next = new ConcurrentBag<string>();
            Parallel.ForEach(level, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, d =>
            {
                if (Path.Exists(Path.Combine(d, ".git")))
                {
                    var at = GitFiles.Find(d, up: false);
                    // A linked worktree has its own git folder, a submodule or a separate git folder does not
                    if (at is { IsBare: false } && at.GitDir == at.CommonDir) found.Add(PathNorm.Native(d));
                    // A ".git" folder without a repository in it hides nothing: go on
                    if (at is not null || File.Exists(Path.Combine(d, ".git"))) return;
                }
                else if (File.Exists(Path.Combine(d, "HEAD")) && GitFiles.Find(d, up: false) is not null) return; // bare
                if (depth < maxDepth) foreach (var s in SubFolders(d)) next.Add(s);
            });
            level = next;
        }
        return found.Order(StringComparer.OrdinalIgnoreCase).ToList();
    }, ct);

    /// <summary>Without links and junctions, which would show a repository twice or never end.</summary>
    static IEnumerable<string> SubFolders(string folder)
    {
        List<string> list = [];
        try
        {
            foreach (var d in new DirectoryInfo(folder).EnumerateDirectories("*", Folders))
                if (!NeverSearched.Contains(d.Name) && !(d.Attributes.HasFlag(FileAttributes.ReparsePoint) && d.LinkTarget is not null)) list.Add(d.FullName);
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }
        return list;
    }

    /// <summary>Agents use root/name, root/id/repository and root/group/id: three levels are enough.</summary>
    const int WorktreeDepth = 3;

    public IReadOnlyList<OrphanFolder> FindOrphans(IEnumerable<(string Root, string? Agent)> managedRoots, CancellationToken ct)
    {
        var res = new List<OrphanFolder>();
        var seen = new HashSet<string>();
        foreach (var (root, agent) in managedRoots)
        {
            var native = PathNorm.Native(root);
            if (native.Length == 0 || !Directory.Exists(native)) continue;
            var todo = new Queue<(string Folder, int Depth)>(); todo.Enqueue((native, 0));
            while (todo.TryDequeue(out var t))
            {
                ct.ThrowIfCancellationRequested();
                if (!seen.Add(PathNorm.Key(t.Folder))) continue; // roots can be inside of each other
                var dot = Path.Combine(t.Folder, ".git");
                if (File.Exists(dot))
                {
                    if (OrphanReason(t.Folder, dot, out var target) is { } reason) res.Add(new(t.Folder, agent, target, GitFiles.NewestWrite(t.Folder), reason));
                }
                else if (t.Depth < WorktreeDepth && !Directory.Exists(dot)) foreach (var s in SubFolders(t.Folder)) todo.Enqueue((s, t.Depth + 1));
            }
        }
        return res;
    }

    /// <summary>Null: the folder is a good worktree, or a submodule, or its repository is in WSL or on another computer and so not known.</summary>
    static string? OrphanReason(string folder, string dotGitFile, out string? target)
    {
        target = GitFiles.TargetOf(dotGitFile);
        if (target is null) return "The .git file is damaged.";
        if (target[0] == '/' || GitFiles.IsElsewhere(target, folder)) return null;
        target = PathNorm.Native(target);
        var admins = Path.GetDirectoryName(target);
        bool isWorktree = Path.GetFileName(admins) == "worktrees";
        if (!Directory.Exists(target))
        {
            var repo = isWorktree ? Path.GetDirectoryName(admins)! : target;
            return isWorktree && Directory.Exists(repo) ? $"The repository {MainOf(repo)} does not list this worktree any more." : $"The repository {MainOf(repo)} does not exist any more.";
        }
        if (GitFiles.WorktreeOf(target) is not { } listed) return isWorktree ? $"The entry in the repository {MainOf(Path.GetDirectoryName(admins)!)} is damaged." : null;
        // Two folders can name the same entry, for example after a copy. git knows only the one that the entry names.
        bool canLook = listed[0] != '/' && !GitFiles.IsElsewhere(listed, folder);
        return PathNorm.Key(listed) == PathNorm.Key(folder) || canLook && PathNorm.Key(GitFiles.FinalPath(listed)) == PathNorm.Key(GitFiles.FinalPath(folder)) ? null
            : $"The repository {MainOf(Path.GetDirectoryName(admins)!)} lists {listed} for this worktree, not this folder.";
    }

    static string MainOf(string common) => Path.GetFileName(common) == ".git" ? Path.GetDirectoryName(common)! : common;
}
