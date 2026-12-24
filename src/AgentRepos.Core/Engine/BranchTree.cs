using AgentRepos.Core.Git;
using AgentRepos.Core.Model;
using AgentRepos.Core.Tracking;

namespace AgentRepos.Core.Engine;

public enum TreeGroup
{
    LocalBranches, OpenBranches,
    /// <summary>The commits are merged or there are none, but the folder has uncommitted files, or its state is not known, or a reset or a rebase removed commits.</summary>
    MergedWithWork,
    DetachedWorktrees, MissingFolders, Stashes, HiddenSnapshots,
    /// <summary>Folders that the repository does not know, so <see cref="BranchTree"/> does not make this group.</summary>
    LeftFolders,
    MergedBranches
}

/// <summary>A branch, worktree, stash or snapshot in the tree of a repository. Exactly one of the four is set.</summary>
public sealed record TreeNode(string Key, BranchInfo? Branch, WorktreeInfo? Worktree, StashInfo? Stash, HiddenWork? Hidden,
    ItemAttribution Attribution, DateTimeOffset? LastActivity, IReadOnlyList<TreeNode> Children)
{
    /// <summary>Work that is only here: uncommitted files, commits that are not pushed, also those of a submodule, or commits that no branch has.</summary>
    public bool AtRisk => Worktree is { Dirty: true } or { UniqueCommits: > 0 } or { DroppedTip: not null } or { ModuleWork.Count: > 0 } or { Exists: false, Missing: WorktreeMissing.NoGitFile }
        || Branch is { HasOpenWork: true, Unpushed: > 0 } or { DroppedTip: not null } || Stash is not null || Hidden is not null;
    /// <summary>The files of the worktree cannot be read now, so uncommitted work can be there.</summary>
    public bool Unknown => Worktree is { Exists: true, StatusError: not null } or { Exists: true, Work: null } or { Exists: false, Missing: WorktreeMissing.NotReachable or WorktreeMissing.NetworkPath };
    /// <summary>A local branch has commits that no remote has. That is usual between two pushes, so it is no risk.</summary>
    public bool NotPushed => Branch is { IsLocalBranch: true, Unpushed: > 0 };
    /// <summary>The item itself is open work, without a look at the items below it.</summary>
    public bool IsOpen => AtRisk || Unknown || NotPushed || Branch is { HasOpenWork: true };
    /// <summary>Shown with the filter "Open work".</summary>
    public bool NeedsAttention => IsOpen || Children.Any(c => c.NeedsAttention);
}

public sealed record TreeSection(TreeGroup Group, IReadOnlyList<TreeNode> Nodes);

/// <summary>
/// Orders the items of a repository as a tree. A branch that was started from another open branch is below it.
/// A worktree is below the branch that it has checked out.
/// </summary>
public static class BranchTree
{
    public static IReadOnlyList<TreeSection> Build(RepoView view, IReadOnlyList<CommitInfo>? openCommits)
    {
        var s = view.Snapshot;
        var worktrees = s.Worktrees.Where(w => w.Branch is not null).ToLookup(w => w.Branch!);
        var parents = openCommits is null ? [] : FindParents(s.Branches, openCommits);
        var children = s.Branches.Where(b => parents.ContainsKey(b.Name)).ToLookup(b => parents[b.Name]);

        TreeNode OfWorktree(WorktreeInfo w) => new(w.Key, null, w, null, null, view.For(w.Key), Activity(w, view.For(w.Key)), []);
        TreeNode OfBranch(BranchInfo b)
        {
            var kids = worktrees[b.Name].Select(OfWorktree).Concat(Sort(children[b.Name].Select(OfBranch))).ToList();
            var a = view.For(b.Key);
            // Agents also touch old branches with read-only commands. Commits and files give the honest date.
            return new(b.Key, b, null, null, null, a, Max([b.TipDate, b.CreatedSource is DateSource.FirstSeen ? null : b.CreatedAt, .. kids.Where(k => k.Worktree is not null).Select(k => k.LastActivity)]), kids);
        }
        static IEnumerable<TreeNode> Sort(IEnumerable<TreeNode> l) => l.OrderByDescending(n => n.LastActivity ?? DateTimeOffset.MinValue).ThenBy(n => n.Key, StringComparer.OrdinalIgnoreCase);

        var names = s.Branches.Select(b => b.Name).ToHashSet(StringComparer.Ordinal);
        // A branch without a commit is not in the list of branches. Its folder can have files all the same.
        bool Alone(WorktreeInfo w) => w.Branch is null || !names.Contains(w.Branch);
        var order = s.LocalBranches.Select((n, i) => (n, i)).ToDictionary(x => x.n, x => x.i);
        var sections = new List<TreeSection>();
        void Add(TreeGroup g, IEnumerable<TreeNode> nodes) { var l = nodes.ToList(); if (l.Count > 0) sections.Add(new(g, l)); }

        Add(TreeGroup.LocalBranches, s.Branches.Where(b => b.IsLocalBranch).OrderBy(b => order.GetValueOrDefault(b.Name, int.MaxValue)).Select(OfBranch));
        Add(TreeGroup.OpenBranches, Sort(s.Branches.Where(b => b.HasOpenWork && !parents.ContainsKey(b.Name)).Select(OfBranch)));
        var merged = Sort(s.Branches.Where(b => !b.IsLocalBranch && !b.HasOpenWork).Select(OfBranch)).ToLookup(n => n.NeedsAttention);
        Add(TreeGroup.MergedWithWork, merged[true]);
        Add(TreeGroup.DetachedWorktrees, Sort(s.Worktrees.Where(w => w.Exists && Alone(w)).Select(OfWorktree)));
        Add(TreeGroup.Stashes, s.Stashes.Select(x => new TreeNode(ItemKeys.Stash(x.Oid), null, null, x, null, ItemAttribution.None, x.At, [])));
        Add(TreeGroup.HiddenSnapshots, Sort(s.Hidden.Select(h => new TreeNode(ItemKeys.Hidden(h.Ref), null, null, null, h, view.For(ItemKeys.Hidden(h.Ref)), h.At, []))));
        Add(TreeGroup.MissingFolders, Sort(s.Worktrees.Where(w => !w.Exists && Alone(w)).Select(OfWorktree)));
        Add(TreeGroup.MergedBranches, merged[false]);
        return sections;
    }

    /// <summary>
    /// Branch name to the open branch that it continues: the first tip of another branch on the way back along the first parents.
    /// </summary>
    internal static Dictionary<string, string> FindParents(IReadOnlyList<BranchInfo> branches, IReadOnlyList<CommitInfo> open)
    {
        var first = new Dictionary<string, string?>(open.Count);
        foreach (var c in open) first[c.Oid] = c.Parents.Count > 0 ? c.Parents[0] : null;
        var tips = new Dictionary<string, string>();
        // Of two branches on the same commit, the older one is the parent for others.
        foreach (var b in branches.Where(b => b.HasOpenWork).OrderBy(b => b.CreatedAt ?? DateTimeOffset.MaxValue).ThenBy(b => b.Name, StringComparer.Ordinal)) tips.TryAdd(b.Tip, b.Name);
        var result = new Dictionary<string, string>();
        foreach (var b in branches)
        {
            if (!b.HasOpenWork) continue;
            var at = first.GetValueOrDefault(b.Tip);
            for (int i = 0; at is not null && i < 5000; i++)
            {
                if (tips.TryGetValue(at, out var p)) { result[b.Name] = p; break; }
                if (!first.TryGetValue(at, out at)) break;
            }
        }
        return result;
    }

    static DateTimeOffset? Activity(WorktreeInfo w, ItemAttribution a) => Max([w.Work?.NewestChange, a.LastAgentActivity, w.CreatedSource is DateSource.FirstSeen ? null : w.CreatedAt]);
    static DateTimeOffset? Max(IEnumerable<DateTimeOffset?> times) => times.Max();
}
