using AgentRepos.Core.Git;
using AgentRepos.Core.Model;

namespace AgentRepos.Core.Tracking;

/// <summary>Decides which agent created a branch or worktree and which agents worked on it.</summary>
public interface IAttributor
{
    /// <param name="openCommits">Commits on no local branch, from <see cref="IRepoReader.ReadOpenCommitsAsync"/>.</param>
    /// <returns>Item key (<see cref="ItemKeys"/>) to attribution, for every branch and worktree with evidence.</returns>
    IReadOnlyDictionary<string, ItemAttribution> Attribute(RepoSnapshot snapshot, IReadOnlyList<CommitInfo> openCommits, IEvidenceStore evidence);
}

/// <summary>One repository with everything that the to-do list and the pop-ups need.</summary>
public sealed record RepoView(RepoConfig Config, RepoSnapshot Snapshot, IReadOnlyDictionary<string, ItemAttribution> Attribution)
{
    public ItemAttribution For(string itemKey) => Attribution.TryGetValue(itemKey, out var a) ? a : ItemAttribution.None;
}

/// <summary>What the user decided about one to-do item.</summary>
public sealed record TodoMark(string Fingerprint, TodoState State, DateTimeOffset? SnoozedUntil);
