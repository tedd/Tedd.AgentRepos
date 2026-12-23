using AgentRepos.Core.Model;

namespace AgentRepos.Core.Git;

[Flags]
public enum RefreshParts
{
    None = 0,
    /// <summary>Branches, creation times, ahead/behind, unpushed counts, open commits, hidden snapshots.</summary>
    Refs = 1,
    /// <summary>The list of worktrees and their HEAD.</summary>
    Worktrees = 2,
    /// <summary>Uncommitted work. The slowest part, one git process per worktree.</summary>
    Status = 4,
    Stashes = 8,
    All = Refs | Worktrees | Status | Stashes
}

/// <param name="WorktreeIds">Limits <see cref="RefreshParts.Status"/> to these worktrees. Null = all.</param>
public sealed record RefreshScope(RefreshParts Parts, IReadOnlySet<string>? WorktreeIds = null)
{
    public static readonly RefreshScope Everything = new(RefreshParts.All);
    public RefreshScope Merge(RefreshScope other) => new(Parts | other.Parts,
        !Parts.HasFlag(RefreshParts.Status) ? other.WorktreeIds
        : !other.Parts.HasFlag(RefreshParts.Status) ? WorktreeIds
        : WorktreeIds is null || other.WorktreeIds is null ? null
        : new HashSet<string>(WorktreeIds.Concat(other.WorktreeIds)));
}

/// <summary>What a folder is. <see cref="MainPath"/> is the main checkout, also when the folder is a linked worktree or a subfolder.</summary>
public sealed record RepoIdentity(RepoState State, string MainPath, string CommonDir, string? RemoteUrl, string? DefaultBranch, IReadOnlyList<string> Branches, string? Error);

/// <summary>Result of a merge test. Valid for one pair of commits.</summary>
/// <param name="Basis">Private text of the reader for a branch that is not merged. With it, a new commit on the local branch that touches other files needs no new test.</param>
public sealed record MergeVerdict(MergeState State, string? MergedCommit, bool? Conflicts, string? Basis = null);

/// <summary>Stores verdicts, because the squash test is slow. Key: branch tip and tip of the local branch.</summary>
public interface IMergeCache
{
    MergeVerdict? Get(string commonDirKey, string tip, string baseTip);
    void Set(string commonDirKey, string tip, string baseTip, MergeVerdict verdict);
    /// <summary>The newest "merged" verdict of a tip against any earlier position of a local branch. Merged work stays merged.</summary>
    MergeVerdict? GetMergedBefore(string commonDirKey, string tip);
    /// <summary>The newest "not merged" verdict of a tip that has a basis, with the tip of the local branch at that time.</summary>
    (string BaseTip, MergeVerdict Verdict)? GetOpenBefore(string commonDirKey, string tip);
    /// <summary>Removes verdicts that no longer count: tips that no branch has, and older bases. The newest "merged" verdict of a present tip stays.</summary>
    void Prune(string commonDirKey, IReadOnlyCollection<string> tips, IReadOnlyCollection<string> baseTips);
}

/// <summary>
/// Reads git repositories. Strictly read-only: no fetch, no index refresh, no objects written into the repository,
/// no change to safe.directory, no hooks started.
/// </summary>
public interface IRepoReader
{
    Task<RepoIdentity> IdentifyAsync(string path, CancellationToken ct);

    /// <summary>
    /// Reads the parts in <paramref name="scope"/> and takes the rest from <paramref name="previous"/>.
    /// The merge state is exact for the cheap cases and <see cref="MergeState.Checking"/> where the slow test is needed
    /// and the cache has no answer. Never throws for a broken repository: the state tells the reason.
    /// </summary>
    Task<RepoSnapshot> ReadAsync(RepoConfig repo, RepoSnapshot? previous, RefreshScope scope, IMergeCache cache, CancellationToken ct);

    /// <summary>Runs the slow rebase and squash tests for all branches in state Checking. Runs at low priority.</summary>
    Task<RepoSnapshot> ResolveMergesAsync(RepoConfig repo, RepoSnapshot snapshot, IMergeCache cache, CancellationToken ct);

    /// <summary>Commits that are on the item and not on a local branch, newest first.</summary>
    Task<IReadOnlyList<CommitInfo>> ReadCommitsAsync(RepoSnapshot snapshot, string tip, int max, CancellationToken ct);

    /// <summary>All commits that are on any branch or detached HEAD and on no local branch, with parents. One git process.</summary>
    Task<IReadOnlyList<CommitInfo>> ReadOpenCommitsAsync(RepoSnapshot snapshot, CancellationToken ct);

    /// <summary>Main checkouts below a folder. Linked worktrees are left out. Does not follow junctions.</summary>
    Task<IReadOnlyList<string>> FindRepositoriesAsync(string folder, int maxDepth, CancellationToken ct);

    /// <summary>Which of the folder names (bin, obj, ...) hold tracked files in this repository. Usually none. The monitor must not ignore these.</summary>
    Task<IReadOnlyList<string>> FindTrackedNoiseAsync(string path, IReadOnlyList<string> names, CancellationToken ct);

    /// <summary>Folders with a .git file whose repository is gone or does not list them.</summary>
    /// <param name="managedRoots">Folder and depth at which worktrees are, with the agent that owns the root.</param>
    IReadOnlyList<OrphanFolder> FindOrphans(IEnumerable<(string Root, string? Agent)> managedRoots, CancellationToken ct);
}

public sealed record CommitInfo(string Oid, IReadOnlyList<string> Parents, DateTimeOffset AuthoredAt, DateTimeOffset CommittedAt, string Author, string AuthorEmail, string Subject, string? CoAuthors = null);
