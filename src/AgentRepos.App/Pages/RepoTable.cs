using AgentRepos.App;
using AgentRepos.Core.Engine;
using AgentRepos.Core.Model;
using AgentRepos.Core.Tracking;

namespace AgentRepos.AppParts;

/// <summary>An agent that worked in a repository, and what it did there.</summary>
public sealed record AgentMark(string Agent, string Tip);

/// <summary>A list that is equal to a list with equal items. So a record with such a list can be compared.</summary>
public sealed class EqualList<T>(IEnumerable<T> items) : List<T>(items)
{
    public override bool Equals(object? o) => o is EqualList<T> l && this.SequenceEqual(l);
    public override int GetHashCode() => Count;
}

/// <summary>The numbers of one repository.</summary>
/// <param name="Files">Changed files in all folders that could be read.</param>
/// <param name="Unknown">Folders whose files are not known.</param>
/// <param name="Open">Branches with work that is not in the local branches.</param>
/// <param name="Unpushed">The branches of <paramref name="Open"/> with commits that no remote has.</param>
public sealed record RepoFacts(RepoView View, int Branches, int Worktrees, int DirtyFolders, int Files, int Unknown, string DirtyTip, int Open, int Unpushed, int Risk, DateTimeOffset? Last, EqualList<AgentMark> Agents);

/// <summary>Counts, sorts and filters the repositories of the overview.</summary>
static class RepoTable
{
    /// <summary>The order without a click on a title: most work at risk first.</summary>
    public const string StartOrder = "risk";
    const int MaxLines = 8;

    /// <param name="chats">Agent to number of chats, see <see cref="TrackerEngine.GetConversationCounts"/>.</param>
    public static RepoFacts Read(RepoView v, IReadOnlyDictionary<string, (int Count, DateTimeOffset? Last)> chats, IReadOnlyCollection<string> tracked, int risk)
    {
        var s = v.Snapshot;
        var dirty = s.Worktrees.Where(w => w.Dirty).ToList();
        // The same worktrees that Coverage counts, and the folders that are not there. A repository that cannot be read is told as one.
        var unknown = !Format.HasData(s) ? [] : s.Worktrees.Where(w => w.Exists ? w.StatusError is not null || w.Work is null : w.Missing is WorktreeMissing.NoGitFile or WorktreeMissing.NotReachable or WorktreeMissing.NetworkPath).ToList();
        var made = s.Branches.Select(b => v.For(b.Key).Creator).OfType<AgentClaim>().Where(c => c.Level >= ClaimLevel.Probable).CountBy(c => c.Agent).ToDictionary();
        var agents = AgentIds.Trackable.Where(tracked.Contains).Concat(made.Keys.Except(AgentIds.Trackable)).Where(a => chats.ContainsKey(a) || made.ContainsKey(a)).Select(a => new AgentMark(a,
            AgentIds.DisplayName(a) + "\n" + (chats.TryGetValue(a, out var c) ? ItemText.Count(c.Count, "chat") + ", last " + Format.Ago(c.Last) : "No chats")
            + (made.TryGetValue(a, out var m) ? "\nCreated " + ItemText.Count(m, "branch", "branches") + " that " + (m == 1 ? "exists" : "exist") + " now" : "")));
        return new(v, s.Branches.Count, s.Worktrees.Count(w => !w.IsMain), dirty.Count, dirty.Sum(w => w.Work!.Total), unknown.Count,
            "Uncommitted work" + Lines(dirty.Except(unknown).ToList(), w => ItemText.Count(w.Work!.Total, "file")) + Lines(unknown, Format.Files),
            s.Branches.Count(b => b.HasOpenWork), s.Branches.Count(b => b.HasOpenWork && b.Unpushed > 0), risk,
            s.Branches.Select(b => b.TipDate).Concat(dirty.Select(w => w.Work!.NewestChange)).Concat(chats.Values.Select(c => c.Last)).Max(), new(agents));
    }

    static string Lines(List<WorktreeInfo> l, Func<WorktreeInfo, string> text) =>
        string.Concat(l.Take(MaxLines).Select(w => $"\n{(w.IsMain ? "Main folder" : w.Branch ?? w.Id)}: {text(w)}")) + (l.Count > MaxLines ? $"\nand {l.Count - MaxLines} more" : "");

    /// <param name="sort">The key of a column, or <see cref="StartOrder"/>.</param>
    public static List<RepoFacts> Select(IEnumerable<RepoFacts> all, string filter, string sort, bool down)
    {
        var rows = all.Where(r => r.View.Config.DisplayName.Contains(filter, StringComparison.OrdinalIgnoreCase) || r.View.Snapshot.Path.Contains(filter, StringComparison.OrdinalIgnoreCase));
        IOrderedEnumerable<RepoFacts> By<T>(Func<RepoFacts, T> key, IComparer<T>? c = null) => down ? rows.OrderByDescending(key, c) : rows.OrderBy(key, c);
        return [.. (sort switch
        {
            "name" => By(r => r.View.Config.DisplayName, StringComparer.OrdinalIgnoreCase),
            "branches" => By(r => r.Branches), "worktrees" => By(r => r.Worktrees), "dirty" => By(r => (r.Files, r.Unknown)), "open" => By(r => r.Open), "unpushed" => By(r => r.Unpushed),
            "last" => By(r => r.Last ?? DateTimeOffset.MinValue),
            _ => rows.OrderByDescending(r => r.Risk)
        }).ThenByDescending(r => r.Last ?? DateTimeOffset.MinValue)];
    }

    /// <summary>A click on a title: numbers start with the largest. The second click turns the order, the third one goes back to the start order.</summary>
    public static (string Sort, bool Down) Click(string key, string sort, bool down)
    {
        bool first = key != "name";
        return sort != key ? (key, first) : down == first ? (key, !first) : (StartOrder, true);
    }

    /// <summary>Why a repository has no numbers.</summary>
    public static string StateText(RepoSnapshot s) => s.State switch
    {
        RepoState.Missing => "The folder does not exist now", RepoState.NotAGitRepository => "This is not a git repository",
        RepoState.DubiousOwnership => "Git refuses to read it: another Windows account owns the folder", _ => s.Error ?? "It cannot be read"
    };

    /// <param name="todo">All items, also the closed ones.</param>
    /// <param name="coverage">What is not known now, or null.</param>
    /// <param name="gap">The part of it that stays until the user does something, or null.</param>
    public static (int Count, string Text) Risk(IEnumerable<TodoItem> todo, string? coverage, string? gap)
    {
        var all = todo.Where(t => t.Urgency == Urgency.AtRisk).ToList();
        var open = all.Where(t => t.State == TodoState.Open).ToList();
        int closed = all.Count - open.Count;
        if (open.Count == 0) return (0, coverage ?? "Nothing needs your attention now" + (closed == 0 ? "" : ". " + ItemText.Count(closed, "item") + (closed == 1 ? " is" : " are") + " done or snoozed"));
        return (open.Count, (open.Exists(t => t.Kind is TodoKind.StatusUnknown or TodoKind.WorktreeUnreachable) ? "Only on this computer or cannot be checked, in " : "Only on this computer, in ")
            + ItemText.Count(open.Select(t => t.RepoId).Distinct().Count(), "repository", "repositories") + (gap is null ? "" : ". " + gap));
    }
}
