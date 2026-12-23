using AgentRepos.Core.Git;
using AgentRepos.Core.Model;
using AgentRepos.Core.Storage;
using AgentRepos.Core.Tracking;

namespace AgentRepos.Core.Engine;

/// <summary>One agent for the overview and for Settings.</summary>
public sealed record AgentStatus(string Agent, bool Tracked, AgentProbe Probe, AgentTotals? Totals, IReadOnlyList<LiveSession> Live,
    bool Syncing, SyncProgress? Progress, string? Error, DateTimeOffset? LastSync);

/// <summary>A message for a pop-up. One for each repository and period.</summary>
/// <param name="Route">Page of the app that shows the item.</param>
public sealed record Notice(string RepoId, string Title, string Text, string? Agent, string Route, DateTimeOffset At, IReadOnlyList<ActivityEvent> Events);

/// <param name="Relation">Plain words, for example "Created it" or "12 edits, 3 commits".</param>
public sealed record RelatedConversation(ConversationRow Row, string Relation);

/// <summary>Everything about one branch, worktree, stash or snapshot, for the dialog.</summary>
public sealed record ItemDetails
{
    public required RepoView Repo { get; init; }
    public required string ItemKey { get; init; }
    public BranchInfo? Branch { get; init; }
    public WorktreeInfo? Worktree { get; init; }
    public StashInfo? Stash { get; init; }
    public HiddenWork? Hidden { get; init; }
    public ItemAttribution Attribution { get; init; } = ItemAttribution.None;
    public IReadOnlyList<CommitInfo> Commits { get; init; } = [];
    /// <summary>More commits exist than <see cref="Commits"/> shows.</summary>
    public bool CommitsCut { get; init; }
    /// <summary>Commit id to agent, where an agent record proves the commit.</summary>
    public IReadOnlyDictionary<string, string> CommitAgents { get; init; } = new Dictionary<string, string>();
    /// <summary>File path in the worktree to the agent that edited it last.</summary>
    public IReadOnlyDictionary<string, string> FileAgents { get; init; } = new Dictionary<string, string>();
    public IReadOnlyList<RelatedConversation> Conversations { get; init; } = [];
    public IReadOnlyList<PullRequestRow> PullRequests { get; init; } = [];
    public DateTimeOffset? DeletionRisk { get; init; }
    /// <summary>The commit part was not read, with the reason.</summary>
    public string? Problem { get; init; }
    /// <summary>The repository is read at this moment, or the changes from the time when the app was closed are not all read yet. The state can be old.</summary>
    public bool Reading { get; init; }
}

/// <summary>A repository where an agent worked and that is not in the list.</summary>
public sealed record RepoSuggestion(string Path, int Conversations, DateTimeOffset? LastActive, IReadOnlyList<string> Agents);

public sealed record AddResult(int Added, int Known, IReadOnlyList<string> Problems);
