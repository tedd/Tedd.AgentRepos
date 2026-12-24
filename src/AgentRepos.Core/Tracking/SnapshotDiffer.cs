using AgentRepos.Core.Model;

namespace AgentRepos.Core.Tracking;

/// <summary>Compares two scans of one repository and tells what happened between them.</summary>
public static class SnapshotDiffer
{
    const string BranchDetail = "Branch ";
    /// <summary>The detail of an event of one of the user's own local branches.</summary>
    internal const string LocalBranch = "local branch";

    /// <param name="before">The last baseline, see <see cref="NextBaseline"/>.</param>
    /// <param name="attribution">For <paramref name="after"/>. It can also have the entries of deleted items from the last time.</param>
    /// <param name="now">The time of an event is the time from git if it lies between the two scans, else this.</param>
    /// <returns>Oldest first. Empty when one of the scans did not work, so a missing drive does not look like deleted branches.</returns>
    public static IReadOnlyList<ActivityEvent> Diff(RepoSnapshot before, RepoSnapshot after, IReadOnlyDictionary<string, ItemAttribution> attribution, DateTimeOffset now)
    {
        if (before.State != RepoState.Ok || after.State != RepoState.Ok || before.RepoId != after.RepoId || ReferenceEquals(before, after)) return [];
        var d = new Differ(before, after, attribution, now);
        d.Branches();
        d.Worktrees();
        return [.. d.Events.OrderBy(e => e.At)];
    }

    /// <summary>
    /// The snapshot to compare the next scan with. A merge test takes some time, so a branch goes from "not merged" to "checking" and then to
    /// "merged". The baseline keeps the last known state meanwhile, else the merge would not be seen. It also survives a scan that failed.
    /// </summary>
    public static RepoSnapshot NextBaseline(RepoSnapshot? baseline, RepoSnapshot after)
    {
        if (baseline is not { State: RepoState.Ok }) return after;
        if (after.State != RepoState.Ok) return baseline;
        bool branches = after.Branches.Any(b => b.Merge == MergeState.Checking), worktrees = after.Worktrees.Any(IsUnsure);
        if (!branches && !worktrees) return after;
        var old = new Dictionary<string, BranchInfo>(StringComparer.Ordinal);
        foreach (var b in baseline.Branches) old.TryAdd(b.Name, b);
        return after with
        {
            Branches = !branches ? after.Branches : [.. after.Branches.Select(b => b.Merge == MergeState.Checking && Former(b, old) is { Merge: not MergeState.Checking and not MergeState.Integration } o ? b with { Merge = o.Merge, MergedInto = o.MergedInto, MergedCommit = o.MergedCommit } : b)],
            Worktrees = !worktrees ? after.Worktrees : [.. after.Worktrees.Select(w => !IsUnsure(w) || baseline.Worktrees.FirstOrDefault(x => x.Id == w.Id) is not { } o || !SameWorktree(o, w) ? w : w.Exists ? w with { Work = o.Work, StatusError = o.StatusError } : o)]
        };
    }

    /// <summary>The files in the folder are not known now. That is no change of the files. But a file in a list that is not complete is still a change.</summary>
    static bool IsUnsure(WorktreeInfo w) => w.Exists ? w.Work is null || w.StatusError is not null && !w.Dirty : IsAway(w);

    /// <summary>The folder can come back, or it is there without its .git file. Nobody removed the worktree.</summary>
    static bool IsAway(WorktreeInfo w) => w is { Exists: false, Missing: WorktreeMissing.NotReachable or WorktreeMissing.NetworkPath or WorktreeMissing.NoGitFile };

    /// <summary>The branch of a new worktree, from its event. Null for other events and for a worktree without a branch.</summary>
    public static string? BranchOf(ActivityEvent e) =>
        e is { Kind: ActivityKind.WorktreeCreated, Detail: { } d } && d.StartsWith(BranchDetail, StringComparison.Ordinal) ? d[BranchDetail.Length..] : null;

    static BranchInfo? Former(BranchInfo b, Dictionary<string, BranchInfo> old) => old.GetValueOrDefault(b.Name) ?? b.FormerNames.Select(old.GetValueOrDefault).FirstOrDefault(o => o is not null);

    /// <summary>git uses the folder name as the id, so a new worktree can get the id of a deleted one. A moved worktree keeps its creation time.</summary>
    static bool SameWorktree(WorktreeInfo a, WorktreeInfo b) => a.IsMain || !Differs(a.CreatedAt, a.CreatedSource, b.CreatedAt, b.CreatedSource);

    /// <summary>True only when both times are from git. The reflog can expire, and then the source changes but not the item.</summary>
    static bool Differs(DateTimeOffset? a, DateSource from, DateTimeOffset? b, DateSource source) =>
        a is { } x && b is { } y && from is DateSource.Reflog or DateSource.WorktreeFolder && source is DateSource.Reflog or DateSource.WorktreeFolder && (x - y).Duration() > TimeSpan.FromSeconds(5);

    sealed class Differ(RepoSnapshot before, RepoSnapshot after, IReadOnlyDictionary<string, ItemAttribution> attribution, DateTimeOffset now)
    {
        public List<ActivityEvent> Events { get; } = [];

        // ---------- branches ----------

        public void Branches()
        {
            var old = new Dictionary<string, BranchInfo>(StringComparer.Ordinal);
            foreach (var b in before.Branches) old.TryAdd(b.Name, b);
            var names = after.Branches.Select(b => b.Name).ToHashSet(StringComparer.Ordinal);
            var gone = old.Values.Where(b => !names.Contains(b.Name)).ToDictionary(b => b.Name, StringComparer.Ordinal);
            // The user can change the list of local branches. That changes the state of many branches, but nothing was merged.
            bool sameLocals = before.LocalBranches.ToHashSet().SetEquals(after.LocalBranches);
            var worktrees = ById(after);

            foreach (var b in after.Branches)
            {
                var o = old.GetValueOrDefault(b.Name);
                if (o is not null && b.CreatedSource == DateSource.Reflog && o.CreatedSource == DateSource.Reflog && Differs(o.CreatedAt, o.CreatedSource, b.CreatedAt, b.CreatedSource))
                {
                    // Deleted and made again under the same name.
                    Deleted(o); o = null;
                }
                else if (o is null && Renamed(b, gone) is { } r)
                {
                    gone.Remove(r.Name);
                    Add(ActivityKind.BranchRenamed, b.Key, b.Name, "was " + r.Name, null, b.Key);
                    o = r;
                }
                if (o is null)
                {
                    var parts = new List<string>();
                    if (b.IsLocalBranch) parts.Add(LocalBranch);
                    if (b.CreatedFrom is { Length: > 0 } from) parts.Add("from " + ItemText.Cut(from.StartsWith("refs/heads/", StringComparison.Ordinal) ? from[11..] : from.StartsWith("refs/remotes/", StringComparison.Ordinal) ? from[13..] : from, 60));
                    if (b.WorktreeId is { Length: > 0 } id && worktrees.TryGetValue(id, out var w)) parts.Add("in " + w.Path);
                    Add(ActivityKind.BranchCreated, b.Key, b.Name, parts.Count == 0 ? null : string.Join(", ", parts), b.CreatedSource is DateSource.Reflog or DateSource.WorktreeFolder ? b.CreatedAt : null, b.Key, true);
                    continue;
                }
                bool local = b.IsLocalBranch || o.IsLocalBranch;
                // A branch without its own commits looks like a merged one.
                bool moved = o.Tip != b.Tip, reset = moved && IsNewLoss(b.DroppedTip, o.DroppedTip, o.OtherDroppedTips);
                if (moved) Add(ActivityKind.BranchUpdated, b.Key, b.Name, reset ? "a reset or rebase removed " + Lost(b.DroppedCommits, b.DroppedTip!) : local ? LocalBranch : NewTip(o, b), reset ? null : b.TipDate, b.Key);
                if (local || reset) continue;
                bool merged = b.IsMerged && o.Merge is MergeState.NotMerged or MergeState.Unrelated && sameLocals;
                if (merged) Add(ActivityKind.BranchMerged, b.Key, b.Name, ItemText.BranchState(b), null, b.Key);
                // A push of the local branch also makes the commits of merged branches "pushed". That is no event of those branches.
                else if (o.Unpushed > 0 && b.Unpushed == 0 && b.Merge is MergeState.NotMerged or MergeState.Unrelated or MergeState.Checking && !o.IsMerged)
                    Add(ActivityKind.BranchPushed, b.Key, b.Name, ItemText.Count(Math.Max(1, ItemText.OwnUnpushed(o) + Math.Max(0, b.Ahead - o.Ahead)), "commit"), null, b.Key);
            }
            foreach (var g in gone.Values) Deleted(g);
        }

        void Deleted(BranchInfo b)
        {
            var parts = new List<string>();
            if (b.IsLocalBranch)
            {
                parts.Add(LocalBranch);
                if (b.Unpushed > 0) parts.Add("last commit " + ItemText.ShortId(b.Tip));
            }
            else
            {
                if (b.Merge != MergeState.Checking) parts.Add(ItemText.BranchState(b));
                // The short id is all that is needed to get the commits back.
                if (b.Merge is MergeState.NotMerged or MergeState.Unrelated or MergeState.Checking && ItemText.OwnUnpushed(b) > 0) parts.Add("last commit " + ItemText.ShortId(b.Tip));
                if (b.DroppedTip is { } lost) parts.Add("last removed commit " + ItemText.ShortId(lost));
            }
            Add(ActivityKind.BranchDeleted, b.Key, b.Name, parts.Count == 0 ? null : string.Join(", ", parts), null, b.Key);
        }

        /// <summary>An older loss comes to the front when the user brings the newest one back.</summary>
        static bool IsNewLoss(string? now, string? before, IReadOnlyList<string> others) => now is not null && now != before && !others.Contains(now);

        static string Lost(int count, string last) => ItemText.Count(Math.Max(1, count), "commit") + ", last commit " + ItemText.ShortId(last);

        /// <summary>git writes the former names into the reflog. When that is lost, the creation time stays the same.</summary>
        static BranchInfo? Renamed(BranchInfo b, Dictionary<string, BranchInfo> gone)
        {
            for (int i = b.FormerNames.Count - 1; i >= 0; i--) if (gone.TryGetValue(b.FormerNames[i], out var f)) return f;
            if (b is not { CreatedSource: DateSource.Reflog, CreatedAt: { } at }) return null;
            // A script can make several branches in one second, so the tip must be the same too.
            var same = gone.Values.Where(g => g.CreatedSource == DateSource.Reflog && g.CreatedAt == at && g.Tip == b.Tip).Take(2).ToList();
            return same.Count == 1 ? same[0] : null;
        }

        static string? NewTip(BranchInfo o, BranchInfo b)
        {
            var subject = b.TipSubject.Length > 0 ? ItemText.Cut(b.TipSubject, 100) : null;
            if (b.Merge == MergeState.NoCommits && o.Merge is MergeState.NotMerged or MergeState.Unrelated) return "it has no own commits any more";
            int added = b.Ahead - o.Ahead;
            if (added > 0) return ItemText.Count(added, "new commit") + (subject is null ? "" : ": " + subject);
            // Not more commits than before: amended, rebased or reset.
            return "new last commit" + (subject is null ? "" : ": " + subject);
        }

        // ---------- worktrees ----------

        static Dictionary<string, WorktreeInfo> ById(RepoSnapshot s)
        {
            var d = new Dictionary<string, WorktreeInfo>(StringComparer.Ordinal);
            foreach (var w in s.Worktrees) d.TryAdd(w.Id, w);
            return d;
        }

        public void Worktrees()
        {
            var old = ById(before);
            IReadOnlyDictionary<string, string> titles = ItemText.WorktreeTitles(after), oldTitles = ItemText.WorktreeTitles(before);
            foreach (var w in after.Worktrees)
            {
                string name = titles.GetValueOrDefault(w.Id) ?? w.Id;
                old.Remove(w.Id, out var o);
                if (o is not null && !SameWorktree(o, w)) { Removed(o); o = null; }
                if (o is null)
                {
                    if (!w.IsMain && w.Exists)
                        Add(ActivityKind.WorktreeCreated, w.Key, name, w.Branch is null ? "no branch" : BranchDetail + w.Branch, w.CreatedSource is DateSource.Reflog or DateSource.WorktreeFolder ? w.CreatedAt : null, w.Key, true);
                    continue;
                }
                if (IsAway(w)) continue;
                if ((o.Exists || IsAway(o)) && !w.Exists) { Add(ActivityKind.WorktreeRemoved, w.Key, name, "the folder was deleted or moved, git still lists it" + Files(o), null, w.Key); continue; }
                // During a rebase git works without a branch. Its commits get one at the end.
                if (w.Head != o.Head && w.Operation is not (GitOperation.Rebase or GitOperation.Bisect))
                    if (w.Branch is null && w.UniqueCommits > o.UniqueCommits) Add(ActivityKind.WorktreeUpdated, w.Key, name, ItemText.Count(w.UniqueCommits - o.UniqueCommits, "new commit") + " on no branch, last commit " + ItemText.ShortId(w.Head), null, w.Key);
                    // Also when a branch is checked out now: its log does not tell about commits of the time before
                    else if (IsNewLoss(w.DroppedTip, o.DroppedTip, o.OtherDroppedTips)) Add(ActivityKind.WorktreeUpdated, w.Key, name, "it moved away from " + Lost(w.DroppedCommits, w.DroppedTip!), null, w.Key);
                if (IsUnsure(o) || IsUnsure(w) || o.Work is not { } was || w.Work is not { } work) continue;
                if (!was.IsDirty && work.IsDirty) Add(ActivityKind.WorktreeDirty, w.Key, name, ItemText.WorkState(work), work.NewestChange, w.Key);
                else if (was.IsDirty && !work.IsDirty)
                    Add(ActivityKind.WorktreeClean, w.Key, name, o.Head != w.Head ? "clean after a new commit" : ItemText.Count(was.Total, "changed file") + (was.Total == 1 ? " is" : " are") + " gone without a commit" + (after.Stashes.Any(s => before.Stashes.All(x => x.Oid != s.Oid)) ? ", there is a new stash" : ""), null, w.Key);
            }
            foreach (var o in old.Values) if (!o.IsMain) Removed(o);

            void Removed(WorktreeInfo w)
            {
                // Without the worktree nothing in git leads to these commits. With the id the user can still make a branch, until git cleans up.
                var commits = w is { Branch: null, UniqueCommits: > 0 } && after.Branches.All(b => b.Tip != w.Head) ? ", it had " + ItemText.Count(w.UniqueCommits, "commit") + " on no branch, last commit " + ItemText.ShortId(w.Head) : "";
                if (w.DroppedTip is { } lost && after.Branches.All(b => b.Tip != lost)) commits += ", it moved away from " + Lost(w.DroppedCommits, lost);
                // The deletion of the folder was already told.
                if (w.Exists || IsAway(w) || commits.Length > 0) Add(ActivityKind.WorktreeRemoved, w.Key, oldTitles.GetValueOrDefault(w.Id) ?? w.Id, (w.Branch is null ? "no branch" : BranchDetail + w.Branch) + Files(w) + commits, null, w.Key);
            }
            static string Files(WorktreeInfo w) => w.Work is { IsDirty: true } x ? ", it had " + ItemText.Count(x.Total, "changed file") : "";
        }

        // ---------- events ----------

        /// <param name="created">The creator is the agent of this event. For other events it is the agent that worked there last.</param>
        void Add(ActivityKind kind, string itemKey, string name, string? detail, DateTimeOffset? at, string attributionKey, bool created = false)
        {
            // The app can be closed for days. Then the time from git is better than the time of the scan.
            var time = at is { } t && t > before.ScannedAt && t < now ? t : now;
            var (agent, level) = Agent(attribution.GetValueOrDefault(attributionKey), created, time);
            Events.Add(new() { RepoId = after.RepoId, Kind = kind, ItemKey = itemKey, Name = name, Agent = agent, AgentLevel = level, At = time, Detail = detail });
        }

        static (string?, ClaimLevel) Agent(ItemAttribution? a, bool created, DateTimeOffset time)
        {
            if (a is null) return (null, ClaimLevel.Unknown);
            if (created) return a.Creator is { } c ? (c.Agent, c.Level) : (null, ClaimLevel.Unknown);
            // Records of agents can come a little later than the change itself.
            var last = a.Contributors.Where(c => c.Commits + c.Edits > 0 && c.Last is not null).MaxBy(c => c.Last);
            if (last?.Last is { } l && (time - l).Duration() < TimeSpan.FromHours(1)) return (last.Agent, ClaimLevel.Probable);
            // The creator is only a hint for later changes.
            return a.Creator is { Level: >= ClaimLevel.Probable } by && a.RunnerUp is null ? (by.Agent, ClaimLevel.Possible) : (null, ClaimLevel.Unknown);
        }
    }
}
