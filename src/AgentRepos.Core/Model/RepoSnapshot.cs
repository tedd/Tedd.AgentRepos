namespace AgentRepos.Core.Model;

public enum RepoState { NotScanned, Ok, Missing, NotAGitRepository, DubiousOwnership, Error }

/// <summary>Relation of a branch to the user's local branches (the "integration" branches of the repository).</summary>
public enum MergeState
{
    /// <summary>Not computed yet. The slow squash and rebase tests still run.</summary>
    Checking,
    /// <summary>This is one of the user's local branches.</summary>
    Integration,
    /// <summary>The tip is an ancestor of a local branch.</summary>
    Merged,
    /// <summary>Each commit has a patch-identical commit in a local branch (rebase or cherry-pick).</summary>
    MergedByRebase,
    /// <summary>A merge changes nothing: the content is in a local branch (squash).</summary>
    MergedBySquash,
    /// <summary>The content was merged earlier; the local branch changed the same lines later.</summary>
    MergedEarlier,
    /// <summary>A new branch without own commits.</summary>
    NoCommits,
    NotMerged,
    /// <summary>No common history with the local branches.</summary>
    Unrelated
}

public enum DateSource { Unknown, Reflog, WorktreeFolder, AgentRecord, FirstSeen }

public enum GitOperation { None, Merge, Rebase, CherryPick, Revert, Bisect }

/// <summary>One scan result of one repository. Immutable: a refresh makes a new object.</summary>
public sealed record RepoSnapshot
{
    public required string RepoId { get; init; }
    /// <summary>Path of the main checkout, with the native separators.</summary>
    public required string Path { get; init; }
    /// <summary>Final path of the common git folder. Two paths with the same value are the same repository.</summary>
    public string CommonDir { get; init; } = "";
    public RepoState State { get; init; }
    public string? Error { get; init; }
    public DateTimeOffset ScannedAt { get; init; }
    /// <summary>Time of the last fetch. Remote facts are only as new as this.</summary>
    public DateTimeOffset? RemoteStateAsOf { get; init; }
    public string? RemoteUrl { get; init; }
    /// <summary>The configured local branches that exist, first one is the primary. Each can be local, remote or both.</summary>
    public IReadOnlyList<string> LocalBranches { get; init; } = [];
    public IReadOnlyList<BranchInfo> Branches { get; init; } = [];
    /// <summary>All worktrees. The main checkout is first and has <see cref="WorktreeInfo.IsMain"/>.</summary>
    public IReadOnlyList<WorktreeInfo> Worktrees { get; init; } = [];
    public IReadOnlyList<StashInfo> Stashes { get; init; } = [];
    /// <summary>Hidden agent snapshots (refs/codex/snapshots/*) with commits that no branch, remote or tag has.</summary>
    public IReadOnlyList<HiddenWork> Hidden { get; init; } = [];

    public WorktreeInfo? Main => Worktrees.FirstOrDefault(w => w.IsMain);
    public WorktreeInfo? WorktreeOf(BranchInfo b) => b.WorktreeId is null ? null : Worktrees.FirstOrDefault(w => w.Id == b.WorktreeId);
}

public sealed record BranchInfo
{
    public required string Name { get; init; }
    public required string Tip { get; init; }
    public DateTimeOffset? TipDate { get; init; }
    public string TipSubject { get; init; } = "";
    public string TipAuthor { get; init; } = "";
    public string TipAuthorEmail { get; init; } = "";
    public string? Upstream { get; init; }
    /// <summary>The upstream was deleted. Typical after a merged pull request.</summary>
    public bool UpstreamGone { get; init; }
    /// <summary>Commits that the primary local branch does not have.</summary>
    public int Ahead { get; init; }
    public int Behind { get; init; }
    /// <summary>Commits that no remote-tracking ref has. Independent of the upstream setting.</summary>
    public int Unpushed { get; init; }
    public MergeState Merge { get; init; }
    /// <summary>The local branch that contains the work, for the merged states.</summary>
    public string? MergedInto { get; init; }
    /// <summary>For squash merges: the commit in the local branch.</summary>
    public string? MergedCommit { get; init; }
    /// <summary>A merge into the primary local branch gives conflicts. Null when unknown.</summary>
    public bool? Conflicts { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateSource CreatedSource { get; init; }
    public string? CreatedFrom { get; init; }
    public IReadOnlyList<string> FormerNames { get; init; } = [];
    /// <summary>Id of the worktree that has this branch checked out. Empty string = the main checkout. Null = none.</summary>
    public string? WorktreeId { get; init; }

    public bool IsLocalBranch => Merge == MergeState.Integration;
    public bool IsMerged => Merge is MergeState.Merged or MergeState.MergedByRebase or MergeState.MergedBySquash or MergeState.MergedEarlier;
    public bool HasOpenWork => Merge is MergeState.NotMerged or MergeState.Unrelated or MergeState.Checking;
    public string Key => ItemKeys.Branch(Name);
}

public sealed record WorktreeInfo
{
    /// <summary>Folder name below &lt;common&gt;/worktrees. Stable when the worktree moves. Empty for the main checkout.</summary>
    public required string Id { get; init; }
    public required string Path { get; init; }
    public bool IsMain { get; init; }
    /// <summary>Null when HEAD is detached.</summary>
    public string? Branch { get; init; }
    public string Head { get; init; } = "";
    /// <summary>False: git still lists the worktree, but the folder is gone.</summary>
    public bool Exists { get; init; } = true;
    public bool Locked { get; init; }
    public string? LockReason { get; init; }
    public GitOperation Operation { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateSource CreatedSource { get; init; }
    /// <summary>Null = not read yet, or the folder is gone.</summary>
    public WorkingState? Work { get; init; }
    /// <summary>For a detached HEAD: commits that no branch, remote or tag has.</summary>
    public int UniqueCommits { get; init; }
    /// <summary>Thread id from &lt;admin&gt;/codex-thread.json, if present.</summary>
    public string? CodexThreadId { get; init; }
    /// <summary>The admin folder has the marker file of the Claude desktop app.</summary>
    public bool ClaudeDesktopMark { get; init; }

    public bool Detached => Branch is null && Exists;
    public bool Dirty => Work is { IsDirty: true };
    public string Key => ItemKeys.Worktree(Id);
}

/// <summary>Uncommitted work in one worktree.</summary>
public sealed record WorkingState
{
    public int Staged { get; init; }
    public int Modified { get; init; }
    public int Deleted { get; init; }
    public int Untracked { get; init; }
    public int Conflicted { get; init; }
    /// <summary>Number of distinct changed paths.</summary>
    public int Total { get; init; }
    /// <summary>The first changed files, at most <see cref="MaxFiles"/>.</summary>
    public IReadOnlyList<ChangedFile> Files { get; init; } = [];
    /// <summary>Newest write time of a changed file. Null when only deletions exist.</summary>
    public DateTimeOffset? NewestChange { get; init; }
    public DateTimeOffset ReadAt { get; init; }

    public const int MaxFiles = 200;
    public bool IsDirty => Total > 0;
}

/// <param name="Path">Relative to the worktree, with '/'.</param>
/// <param name="Status">M, A, D, R, C, T, U (conflict) or ? (untracked).</param>
public sealed record ChangedFile(string Path, char Status, DateTimeOffset? WrittenAt);

public sealed record StashInfo(int Index, string Oid, DateTimeOffset At, string Message, string? Branch);

public sealed record HiddenWork(string Ref, string Oid, DateTimeOffset? At, string Subject, int UniqueCommits);

/// <summary>A folder with a .git file whose repository does not list it any more. Files in it are invisible to git tools.</summary>
public sealed record OrphanFolder(string Path, string? Agent, string? GitDirTarget, DateTimeOffset? LastWrite, string Reason);

/// <summary>Keys of items in one repository. Used in the index, the to-do list and the UI.</summary>
public static class ItemKeys
{
    public static string Branch(string name) => "branch:" + name;
    /// <param name="id">Admin id, or empty for the main checkout.</param>
    public static string Worktree(string id) => "worktree:" + id;
    public static string Stash(string oid) => "stash:" + oid;
    public static string Hidden(string refName) => "hidden:" + refName;
    public static string Orphan(string path) => "orphan:" + path;
}
