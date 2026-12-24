namespace AgentRepos.Core.Model;

public enum TodoKind
{
    WorktreeUncommitted, DetachedCommits, HiddenSnapshot, OrphanFolder,
    BranchUnpushed, MainUncommitted, Stash, BranchNotMerged,
    /// <summary>One of the user's own local branches has commits that no remote has, and nothing happened there in the idle period.</summary>
    LocalBranchUnpushed,
    /// <summary>A submodule of a clean worktree has commits or stashes that no remote has.</summary>
    SubmoduleUnpushed,
    /// <summary>A reset or a rebase removed commits from a branch, or a folder moved away from commits without a branch, and nothing else has them.</summary>
    DroppedCommits,
    /// <summary>The status of a worktree cannot be read, so uncommitted work can be there.</summary>
    StatusUnknown,
    /// <summary>The folder of a worktree is not reachable now, or it lost its .git file.</summary>
    WorktreeUnreachable,
    CleanupMergedWorktree, CleanupMissingFolder, CleanupIdleWorktree,
    /// <summary>A branch without own commits and without a worktree.</summary>
    CleanupEmptyBranch
}

/// <summary>Groups of the to-do list in display order.</summary>
public enum Urgency
{
    /// <summary>The only copy of the work is on this disk.</summary>
    AtRisk,
    /// <summary>The work is not in a local branch, but it is pushed or an agent uses it now. Or it is in a local branch that is not pushed.</summary>
    NotMerged,
    /// <summary>No loss possible, only clutter.</summary>
    Cleanup
}

public enum TodoState { Open, Done, Snoozed }

public sealed record TodoItem
{
    public required string RepoId { get; init; }
    public required string RepoName { get; init; }
    public required string ItemKey { get; init; }
    public required TodoKind Kind { get; init; }
    public required Urgency Urgency { get; init; }
    /// <summary>Branch name, or the part of the worktree path that identifies it.</summary>
    public required string Title { get; init; }
    /// <summary>One sentence: what is wrong and what can be lost.</summary>
    public required string Why { get; init; }
    public string? Branch { get; init; }
    public string? Path { get; init; }
    public int Files { get; init; }
    public int Commits { get; init; }
    /// <summary>The item has commits that no local branch has, also when its first problem is another one (uncommitted files).</summary>
    public bool Unmerged { get; init; }
    /// <summary>The text of the item names commits of its branch that only this computer has.</summary>
    public bool Unpushed { get; init; }
    /// <summary>The text of the item names commits that no branch has.</summary>
    public bool Loose { get; init; }
    public DateTimeOffset? LastActivity { get; init; }
    /// <summary>Something changed in the idle period, or an agent session is live there.</summary>
    public bool InProgress { get; init; }
    /// <summary>Time after which an agent application can delete the work by itself.</summary>
    public DateTimeOffset? DeletionRisk { get; init; }
    public ItemAttribution Attribution { get; init; } = ItemAttribution.None;
    /// <summary>Changes when the item changes. A "done" mark is valid only for the same fingerprint.</summary>
    public required string Fingerprint { get; init; }
    public TodoState State { get; init; }
    public DateTimeOffset? SnoozedUntil { get; init; }
    /// <summary>Set for the second item of the same branch, so that the user can close each of them.</summary>
    public string? Part { get; init; }
    /// <summary>The key of the mark of the user.</summary>
    public string MarkKey => Part is null ? ItemKey : ItemKey + "|" + Part;
    public string Key => RepoId + "|" + MarkKey;
}

public enum ActivityKind
{
    BranchCreated, BranchUpdated, BranchDeleted, BranchRenamed, BranchMerged, BranchPushed,
    WorktreeCreated, WorktreeRemoved, WorktreeDirty, WorktreeClean,
    /// <summary>New commits in a worktree without a branch.</summary>
    WorktreeUpdated
}

/// <summary>A change that the app saw. Kept in the index and shown in the activity list and in pop-ups.</summary>
public sealed record ActivityEvent
{
    public long Id { get; init; }
    public required string RepoId { get; init; }
    public required ActivityKind Kind { get; init; }
    public required string ItemKey { get; init; }
    public required string Name { get; init; }
    public string? Agent { get; init; }
    public ClaimLevel AgentLevel { get; init; }
    public DateTimeOffset At { get; init; }
    public string? Detail { get; init; }
}
