namespace AgentRepos.Core.Model;

public enum ClaimLevel { Unknown, Possible, Probable, Certain }

/// <summary>Who created an item and who worked on it. An item without evidence has <see cref="Creator"/> = null.</summary>
public sealed record ItemAttribution
{
    public static readonly ItemAttribution None = new();

    public AgentClaim? Creator { get; init; }
    /// <summary>Set when a second agent has almost the same score. Then show both names.</summary>
    public AgentClaim? RunnerUp { get; init; }
    public IReadOnlyList<Contributor> Contributors { get; init; } = [];
    /// <summary>Strongest first.</summary>
    public IReadOnlyList<EvidenceLine> Evidence { get; init; } = [];
    /// <summary>Last recorded agent activity on the item (edit, commit, or git command).</summary>
    public DateTimeOffset? LastAgentActivity { get; init; }
}

public sealed record AgentClaim(string Agent, ClaimLevel Level, DateTimeOffset? At, long? ConversationId, string? ConversationTitle);

public sealed record Contributor(string Agent, int Commits, int Edits, DateTimeOffset? First, DateTimeOffset? Last, long? ConversationId, string? ConversationTitle);

/// <param name="Text">A full sentence for the user, for example: Claude ran "git worktree add -b feat/x" at 13:53.</param>
public sealed record EvidenceLine(string Agent, bool IsCreatorEvidence, int Points, string Code, string Text, DateTimeOffset? At, long? ConversationId);
