using AgentRepos.Core.Model;

namespace AgentRepos.Core.Tracking;

/// <param name="ConversationId">Id of the main conversation. Records of a subagent belong to the conversation that started it.</param>
public sealed record GitActionRow(long ConversationId, string Agent, GitVerb Verb, string? Branch, string? PathKey, string? FolderKey,
    DateTimeOffset? StartedAt, DateTimeOffset? EndedAt, bool? Succeeded, bool IsDynamic, bool Confirmed, string Command);

/// <summary>Uses of paths, summed per main conversation.</summary>
public sealed record PathUseRow(long ConversationId, string Agent, int Count, int Paths, DateTimeOffset? First, DateTimeOffset? Last);

public sealed record CommitClaimRow(long ConversationId, string Agent, string Sha, string? Branch, DateTimeOffset? At);
public sealed record AgentWorktreeRow(long? ConversationId, string Agent, string PathKey, string? Branch, string? SourceBranch, string? RepoPathKey, DateTimeOffset? CreatedAt, string Registry, DateTimeOffset? DeletionRisk);
public sealed record BranchLinkRow(long ConversationId, string Agent, string Branch, string? RepoPathKey, BranchRelation Relation, DateTimeOffset? At);
public sealed record PullRequestRow(long ConversationId, string Agent, string Url, int Number, string? Repository, string? Branch, string? State, DateTimeOffset? At);

/// <summary>Facts from the agents' own records, for the attribution of branches and worktrees.</summary>
public interface IEvidenceStore
{
    /// <summary>Increases with every write of agent data. Use it to skip work.</summary>
    long Version { get; }
    /// <summary>Increases only when the records for the attribution change: git actions, agent worktrees, branch links, or a conversation that moved to another main conversation.</summary>
    long RecordsVersion { get; }
    /// <summary>All commands that create, rename or delete a branch or worktree. Some thousand rows.</summary>
    IReadOnlyList<GitActionRow> GetRefActions();
    /// <summary>Commit and push commands that ran in or below a folder, or with an unknown folder, in a period.</summary>
    IReadOnlyList<GitActionRow> GetCommitActions(DateTimeOffset from, DateTimeOffset to);
    /// <summary>File edits below a folder. <paramref name="exceptUnder"/> are nested worktrees that count for themselves.</summary>
    IReadOnlyList<PathUseRow> GetEdits(string folderKey, IReadOnlyList<string> exceptUnder);
    /// <summary>Conversations that had their working folder in or below a folder.</summary>
    IReadOnlyList<PathUseRow> GetSessions(string folderKey, IReadOnlyList<string> exceptUnder);
    /// <summary>The last agent edit of each file: file key to (agent, conversation, time).</summary>
    IReadOnlyDictionary<string, (string Agent, long ConversationId, DateTimeOffset? At)> GetLastEditors(IReadOnlyCollection<string> fileKeys);
    /// <summary>All claims whose short hash fits one of the full object ids.</summary>
    IReadOnlyList<CommitClaimRow> GetCommitClaims(IReadOnlyCollection<string> oids);
    IReadOnlyList<AgentWorktreeRow> GetAgentWorktrees();
    IReadOnlyList<BranchLinkRow> GetBranchLinks();
    IReadOnlyList<PullRequestRow> GetPullRequests();
    string? GetConversationTitle(long conversationId);
    /// <summary>Finds the main conversation by the agent's own id (full id or a unique prefix).</summary>
    long? FindConversation(string agent, string sourceIdPrefix);
}
