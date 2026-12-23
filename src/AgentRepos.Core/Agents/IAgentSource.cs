using AgentRepos.Core.Model;

namespace AgentRepos.Core.Agents;

/// <summary>
/// Reads the conversations of one agent and writes them to the index of this app.
/// Rules for every implementation:
/// 1. Never write to the agent's files. Open databases with <see cref="ForeignDb"/>, files with FileShare.ReadWrite | Delete.
/// 2. Never open files with credentials. Use allow-lists of file names.
/// 3. Be incremental and idempotent: a sync without changes reads almost nothing, a repeated batch changes nothing.
/// 4. Skip data that does not parse. The formats are private and change without notice.
/// 5. Write newest data first, in batches, so that the UI fills while the first sync runs.
/// </summary>
public interface IAgentSource
{
    string AgentId { get; }
    AgentProbe Probe();
    /// <summary>Folders to watch through the change journal.</summary>
    IReadOnlyList<AgentWatch> Watches { get; }
    /// <summary>Files that the agent keeps open. The journal reports only their first write, so length and time are polled.</summary>
    IReadOnlyList<string> PolledFiles { get; }
    Task SyncAsync(IAgentIndex index, SyncRequest request, IProgress<SyncProgress>? progress, CancellationToken ct);
    /// <summary>Sessions that run now. Must be cheap; called every few seconds while the window is visible.</summary>
    IReadOnlyList<LiveSession> GetLiveSessions();
}

/// <summary>The part of the index that a reader of one agent can use. All calls are thread safe.</summary>
public interface IAgentIndex
{
    FileCursor? GetCursor(string path);
    /// <summary>All cursors whose path starts with the prefix. For a cheap comparison with a folder listing.</summary>
    IReadOnlyDictionary<string, FileCursor> GetCursors(string pathPrefix);
    /// <summary>Free key/value state of the reader, for example a watermark.</summary>
    string? GetState(string key);
    /// <summary>Writes everything in one transaction. Cursor and state are stored together with the data.</summary>
    void Commit(ImportBatch batch);
}

/// <summary>Collects records for one transaction. Not thread safe.</summary>
public sealed class ImportBatch
{
    public List<ConversationUpsert> Conversations { get; } = [];
    public List<MessageUpsert> Messages { get; } = [];
    public List<UsageUpsert> Usage { get; } = [];
    public List<PathTouch> Paths { get; } = [];
    public List<GitActionUpsert> GitActions { get; } = [];
    public List<CommitClaim> Commits { get; } = [];
    public List<AgentWorktree> Worktrees { get; } = [];
    public List<BranchLink> BranchLinks { get; } = [];
    public List<PullRequestLink> PullRequests { get; } = [];
    /// <summary>Replaces the reading with the same window if this one is newer.</summary>
    public List<QuotaReading> Quota { get; } = [];
    public List<FileCursor> Cursors { get; } = [];
    public Dictionary<string, string> State { get; } = [];
    /// <summary>
    /// Conversations whose messages, paths, git actions and commits are deleted before this batch is written.
    /// Use it when a source file was rewritten and must be read again from the start.
    /// </summary>
    public HashSet<string> ResetConversations { get; } = [];

    public int Count => Conversations.Count + Messages.Count + Usage.Count + Paths.Count + GitActions.Count + Commits.Count + Worktrees.Count + BranchLinks.Count + PullRequests.Count + Quota.Count;
    public bool IsEmpty => Count == 0 && Cursors.Count == 0 && State.Count == 0 && ResetConversations.Count == 0;
}

/// <summary>Base folders of the agent data. Tests point them to a fixture folder.</summary>
public sealed record AgentPaths(string UserProfile, string AppData, string LocalAppData)
{
    public static AgentPaths Current => new(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
}
