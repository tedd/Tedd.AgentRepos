namespace AgentRepos.Core.Model;

public enum ConversationKind { Main, Subagent }
public enum MessageRole { User = 0, Assistant = 1, Tool = 2, Notice = 3 }
public enum TokenCoverage { Unknown, NotRecorded, Partial, Recorded }
public enum PathUse { WorkingFolder, Edit }
public enum BranchRelation { StartedOn, Interacted, Wrote, Created }

/// <summary>What an agent reader found on this computer.</summary>
/// <param name="Found">Data of the agent exists.</param>
/// <param name="Detail">Short text for Settings: the data folder, or why nothing can be read.</param>
public sealed record AgentProbe(bool Found, string Detail);

/// <summary>A folder tree that tells about new agent activity.</summary>
/// <param name="Path">Absolute folder. It does not need to exist.</param>
/// <param name="Recursive">Also report changes in subfolders.</param>
public sealed record AgentWatch(string Path, bool Recursive);

/// <summary>What to read. A full sync is still incremental: it compares every file with its stored cursor.</summary>
public sealed record SyncRequest(bool Full, IReadOnlyCollection<string> ChangedFolders, IReadOnlyCollection<string> ChangedFiles)
{
    public static readonly SyncRequest Everything = new(true, [], []);
}

/// <param name="Stage">Short text, for example "Reading conversations".</param>
public sealed record SyncProgress(string Agent, string Stage, int Done, int Total);

/// <summary>An agent process that is active now.</summary>
public sealed record LiveSession(string Agent, string SourceId, string? Title, string? Folder, bool Busy, DateTimeOffset UpdatedAt);

/// <summary>Null means: leave the stored value as it is.</summary>
public sealed record ConversationUpsert
{
    /// <summary>Id in the agent's own store. Unique per agent.</summary>
    public required string SourceId { get; init; }
    /// <summary>Id of the conversation that started this one. Set only for <see cref="ConversationKind.Subagent"/>.</summary>
    public string? ParentSourceId { get; init; }
    public ConversationKind Kind { get; init; }
    public string? Title { get; init; }
    public string? Model { get; init; }
    public string? Folder { get; init; }
    /// <summary>Branch at the start, as the agent recorded it. A weak hint.</summary>
    public string? Branch { get; init; }
    public string? RemoteUrl { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? LastActiveAt { get; init; }
    public bool? Archived { get; init; }
    /// <summary>File or database that holds the original.</summary>
    public string? SourcePath { get; init; }
    public TokenCoverage? Tokens { get; init; }
    /// <summary>Limit of the source that the user must know, for example "Tool calls are not available". An empty text removes the stored note.</summary>
    public string? Note { get; init; }
}

/// <param name="SourceKey">Unique in the conversation. A second write with the same key replaces the text.</param>
/// <param name="Seq">Display order in the conversation.</param>
/// <param name="Text">Message text. For <see cref="MessageRole.Tool"/>: tool name, a colon, and the main argument, at most 200 characters. Never tool output.</param>
public sealed record MessageUpsert(string SourceId, string SourceKey, long Seq, MessageRole Role, string Text, DateTimeOffset? At);

/// <summary>Token counts. The store keeps the highest value per field for one key, so repeated writes are safe.</summary>
/// <param name="Key">Unique per agent. For Claude the message id; for thread totals the thread id.</param>
/// <param name="OwnerRank">When two conversations claim the same key, the lower rank wins.</param>
/// <param name="Input">Input tokens without cache reads and cache writes.</param>
/// <param name="Output">Output tokens, with reasoning tokens.</param>
public sealed record UsageUpsert(string Key, string SourceId, string? Model, DateTimeOffset? At, long Input, long CacheWrite, long CacheRead, long Output, long OwnerRank = 0);

/// <summary>An agent worked in a folder or edited a file. Counts are added per (conversation, path, use).</summary>
/// <param name="Path">Absolute path in any style. The store normalizes it.</param>
/// <param name="Count">Number of new uses in this batch. The store adds it.</param>
public sealed record PathTouch(string SourceId, string Path, PathUse Use, DateTimeOffset? First, DateTimeOffset? Last, int Count);

public enum GitVerb { BranchCreate, WorktreeAdd, BranchRename, BranchDelete, WorktreeRemove, Commit, Push, Checkout }

/// <summary>A git command that an agent ran.</summary>
/// <param name="SourceKey">Unique in the conversation: tool call id and position of the command in the call.</param>
/// <param name="IsDynamic">The name or path has a shell variable, so it is not literal.</param>
/// <param name="Confirmed">git's own output in the tool result names the branch or worktree.</param>
/// <param name="Command">Only the git command, at most 200 characters.</param>
public sealed record GitActionUpsert(string SourceId, string SourceKey, GitVerb Verb, string? Branch, string? Path, string? Folder,
    DateTimeOffset? StartedAt, DateTimeOffset? EndedAt, bool? Succeeded, bool IsDynamic, bool Confirmed, string Command);

/// <summary>git printed "[branch sha]" in a tool result of this conversation.</summary>
public sealed record CommitClaim(string SourceId, string Sha, string? Branch, string? Folder, DateTimeOffset? At);

/// <summary>An entry of the agent's own worktree registry. The store never deletes one: agents forget them.</summary>
/// <param name="Registry">Text for the user, for example "the worktree list of the Claude app".</param>
/// <param name="DeletionRisk">Time after which the agent application can delete the folder by itself.</param>
public sealed record AgentWorktree(string Path, string? Branch, string? SourceBranch, string? RepoPath, DateTimeOffset? CreatedAt, string? SourceId, string Registry, DateTimeOffset? DeletionRisk = null);

/// <summary>The agent's own store connects a conversation to a branch.</summary>
public sealed record BranchLink(string SourceId, string Branch, string? RepoPath, BranchRelation Relation, DateTimeOffset? At);

public sealed record PullRequestLink(string SourceId, string Url, int Number, string? Repository, string? Branch, string? State, DateTimeOffset? At);

/// <summary>One quota window. Show it only with its age.</summary>
/// <param name="Window">Stable key, for example "weekly" or "five_hour".</param>
/// <param name="UsedPercent">0 to 100, or null when unknown.</param>
/// <param name="ResetIsEstimated">The reset time is projected from earlier windows.</param>
/// <param name="LimitReached">The agent refused a request in this window.</param>
public sealed record QuotaReading(string Window, string Label, double? UsedPercent, DateTimeOffset? ResetsAt, bool ResetIsEstimated, bool LimitReached, DateTimeOffset AsOf, string? Note);

/// <summary>Read position in a file that only grows.</summary>
/// <param name="FileId">Volume serial and file id, or empty. A different id means a different file.</param>
/// <param name="HeadHash">Hash of the first <paramref name="HeadLength"/> bytes. A different hash means that the file was rewritten.</param>
/// <param name="State">Reader state that must survive a restart, for example the last sequence number.</param>
public sealed record FileCursor(string Path, long Size, long Offset, string FileId, int HeadLength, string HeadHash, long LastWriteUtcTicks, string? State = null);
