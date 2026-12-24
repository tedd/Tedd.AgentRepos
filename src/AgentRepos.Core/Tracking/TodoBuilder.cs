using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using AgentRepos.Core.Model;

namespace AgentRepos.Core.Tracking;

/// <summary>
/// Makes the list of work that was left behind. One item per fact: the folder with uncommitted files also tells about the commits of its
/// branch, and then the branch has no item of its own.
/// </summary>
public static class TodoBuilder
{
    /// <param name="marks">Key: <see cref="TodoItem.Key"/>.</param>
    /// <param name="idle">Work that changed in this period is in progress and not a warning.</param>
    /// <returns>All items in display order. Items that the user marked are in the list with their <see cref="TodoItem.State"/>.</returns>
    public static IReadOnlyList<TodoItem> Build(IReadOnlyList<RepoView> repos, IReadOnlyList<OrphanFolder> orphans, IReadOnlyList<LiveSession> live,
        IReadOnlyList<AgentWorktreeRow> agentWorktrees, IReadOnlyDictionary<string, TodoMark> marks, TimeSpan idle, DateTimeOffset now) =>
        new Builder(repos, live, agentWorktrees, marks, idle, now).Build(orphans);

    /// <summary>The order of the kinds in a group: what gets lost most easily goes first.</summary>
    internal static readonly TodoKind[] Order =
    [
        TodoKind.WorktreeUncommitted, TodoKind.DetachedCommits, TodoKind.DroppedCommits, TodoKind.SubmoduleUnpushed, TodoKind.HiddenSnapshot, TodoKind.OrphanFolder, TodoKind.BranchUnpushed, TodoKind.MainUncommitted, TodoKind.Stash,
        TodoKind.StatusUnknown, TodoKind.WorktreeUnreachable, TodoKind.BranchNotMerged, TodoKind.LocalBranchUnpushed, TodoKind.CleanupMergedWorktree, TodoKind.CleanupMissingFolder, TodoKind.CleanupIdleWorktree, TodoKind.CleanupEmptyBranch
    ];

    /// <param name="busy">Somebody works there now, so it is not forgotten.</param>
    internal static Urgency UrgencyOf(TodoKind kind, bool busy) => kind switch
    {
        TodoKind.CleanupMergedWorktree or TodoKind.CleanupMissingFolder or TodoKind.CleanupIdleWorktree or TodoKind.CleanupEmptyBranch => Urgency.Cleanup,
        TodoKind.BranchNotMerged or TodoKind.LocalBranchUnpushed => Urgency.NotMerged,
        // Also for a kind that is not named here. Only the kinds above are harmless.
        _ => busy ? Urgency.NotMerged : Urgency.AtRisk
    };

    /// <summary>When the app of an agent deletes the folder. The first date counts if more than one agent has it in its list.</summary>
    /// <param name="rows">The entries of the agents for this folder.</param>
    internal static DateTimeOffset? DeletionRisk(IEnumerable<AgentWorktreeRow> rows, WorktreeInfo w)
    {
        // An entry from before the worktree is about a deleted worktree at the same path.
        bool dated = w.CreatedSource is DateSource.Reflog or DateSource.WorktreeFolder;
        return rows.Where(x => x.DeletionRisk is not null && !(dated && x.CreatedAt < w.CreatedAt - TimeSpan.FromMinutes(10))).GroupBy(x => x.Agent).Select(g => g.MaxBy(x => x.CreatedAt)!.DeletionRisk).Min();
    }

    /// <param name="Rank">Order between items of the same kind.</param>
    sealed record Entry(TodoItem Item, int Rank);

    sealed class Builder
    {
        readonly IReadOnlyList<RepoView> _repos;
        readonly IReadOnlyDictionary<string, TodoMark> _marks;
        readonly TimeSpan _idle;
        readonly DateTimeOffset _now;
        readonly ILookup<string, AgentWorktreeRow> _agentWorktrees;
        readonly IReadOnlyList<LiveSession> _live;
        readonly Dictionary<string, string> _liveAt = new(StringComparer.Ordinal);
        readonly HashSet<string> _known = new(StringComparer.Ordinal);
        readonly List<Entry> _out = [];

        public Builder(IReadOnlyList<RepoView> repos, IReadOnlyList<LiveSession> live, IReadOnlyList<AgentWorktreeRow> agentWorktrees, IReadOnlyDictionary<string, TodoMark> marks, TimeSpan idle, DateTimeOffset now)
        {
            _repos = repos; _live = live; _marks = marks; _idle = idle; _now = now;
            _agentWorktrees = agentWorktrees.Where(w => w.DeletionRisk is not null).ToLookup(w => w.PathKey, StringComparer.Ordinal);
            foreach (var r in repos) if (IsKnown(r.Snapshot)) foreach (var w in r.Snapshot.Worktrees) _known.Add(PathNorm.Key(w.Path));
            // A session belongs to the innermost worktree. A worktree inside the main folder must not make the main folder busy.
            foreach (var s in live)
                for (var k = PathNorm.Key(s.Folder); k.Length > 0; k = k.LastIndexOf('/') is > 0 and var i ? k[..i] : "")
                    if (_known.Contains(k)) { _liveAt.TryAdd(k, s.Agent); break; }
        }

        /// <summary>After a failed scan the snapshot keeps the data of the last good one. The work is still there, also when git answered too late once.</summary>
        static bool IsKnown(RepoSnapshot s) => s is { State: RepoState.Ok } or { State: RepoState.Error, CommonDir.Length: > 0, Branches.Count: > 0 };

        public List<TodoItem> Build(IReadOnlyList<OrphanFolder> orphans)
        {
            foreach (var r in _repos) if (IsKnown(r.Snapshot)) Repo(r);
            foreach (var o in orphans) Orphan(o);
            return [.. _out.OrderBy(e => e.Item.Urgency).ThenBy(e => Array.IndexOf(Order, e.Item.Kind)).ThenBy(e => e.Rank).ThenByDescending(e => Math.Max(e.Item.Files, e.Item.Commits))
                .ThenBy(e => e.Item.LastActivity ?? DateTimeOffset.MinValue).ThenBy(e => e.Item.RepoName, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.Item.Title, StringComparer.OrdinalIgnoreCase).Select(e => e.Item)];
        }

        // ---------- one repository ----------

        void Repo(RepoView r)
        {
            var s = r.Snapshot;
            var primary = s.LocalBranches.Count > 0 ? s.LocalBranches[0] : null;
            var branches = new Dictionary<string, BranchInfo>(StringComparer.Ordinal);
            foreach (var b in s.Branches) branches.TryAdd(b.Name, b);
            IReadOnlyDictionary<string, string>? titles = null;
            var worktrees = new Dictionary<string, WorktreeInfo>(StringComparer.Ordinal);
            var told = new HashSet<string>(StringComparer.Ordinal); // branches that the item of a worktree describes

            foreach (var w in s.Worktrees)
            {
                worktrees.TryAdd(w.Id, w);
                var b = w.Branch is null ? null : branches.GetValueOrDefault(w.Branch);
                Worktree(r, w, b, primary, () => (b?.IsLocalBranch == true ? null : w.Branch) ?? (titles ??= ItemText.WorktreeTitles(s)).GetValueOrDefault(w.Id) ?? w.Id);
                if (w is { Exists: true, Dirty: true, Branch: { } name }) told.Add(name);
            }
            var tips = s.Branches.ToLookup(b => b.Tip, b => b.Name, StringComparer.Ordinal);
            foreach (var b in s.Branches) if (!told.Contains(b.Name)) Branch(r, b, b.WorktreeId is null ? null : worktrees.GetValueOrDefault(b.WorktreeId), primary, tips[b.Tip].FirstOrDefault(n => n != b.Name));
            foreach (var x in s.Stashes)
                Add(r, ItemKeys.Stash(x.Oid), TodoKind.Stash, x.Message.Length > 0 ? ItemText.Cut(x.Message, 100) : "stash@{" + x.Index.ToString(CultureInfo.InvariantCulture) + "}",
                    "A stash" + (x.Branch is null ? "" : " of the branch " + x.Branch) + ". It was made " + ItemText.Age(x.At, _now) + ". Only this computer has it, and dropping it is final.",
                    x.Oid, 0, null, IsRecent(x.At), x.At, ItemAttribution.None, branch: x.Branch);
            foreach (var h in s.Hidden)
            {
                var them = h.UniqueCommits == 1 ? "it" : "them";
                Add(r, ItemKeys.Hidden(h.Ref), TodoKind.HiddenSnapshot, h.Subject.Length > 0 ? ItemText.Cut(h.Subject, 100) : h.Ref[(h.Ref.LastIndexOf('/') + 1)..],
                    ItemText.Count(h.UniqueCommits, "commit") + " in a hidden snapshot, on no branch. " + (h.At is null ? "" : "It was saved " + ItemText.Age(h.At, _now) + ". ") + "Normal git tools do not show " + them + ", and git can delete " + them + ".",
                    h.Oid, 0, null, IsRecent(h.At), h.At, r.For(ItemKeys.Hidden(h.Ref)), commits: h.UniqueCommits);
            }
        }

        void Worktree(RepoView r, WorktreeInfo w, BranchInfo? b, string? primary, Func<string> title)
        {
            // The local branch moves with the daily work, so it does not tell about the files here.
            var own = b is null or { IsLocalBranch: true } ? null : b;
            var ofBranch = own is null ? ItemAttribution.None : r.For(own.Key);
            var a = r.Attribution.GetValueOrDefault(w.Key) ?? ofBranch;
            var key = PathNorm.Key(w.Path);
            var live = _liveAt.GetValueOrDefault(key);
            var last = Latest(w.Work?.NewestChange, a.LastAgentActivity, ofBranch.LastAgentActivity, own?.TipDate, w.ModuleWork.Max(m => m.At), w.IsMain || w.CreatedSource == DateSource.FirstSeen ? null : w.CreatedAt);
            bool busy = live is not null || IsRecent(last);
            var risk = DeletionRisk(_agentWorktrees[key], w);

            // An error of the whole scan says nothing about this folder.
            bool unknown = w.Exists && (w.StatusError is not null || w.Work is null && r.Snapshot.State == RepoState.Ok);
            bool away = !w.Exists && w.Missing is not (WorktreeMissing.None or WorktreeMissing.Deleted);
            int loose = b is null ? w.UniqueCommits : 0;
            // A branch tells about its own reset.
            var dropped = w.DroppedTip == b?.DroppedTip ? null : w.DroppedTip;

            void Item(TodoKind kind, string why, int commits = 0, int rank = 0, bool unmerged = false, Urgency? urgency = null)
            {
                // Only the text of an item with uncommitted files tells about the branch.
                bool local = w.Dirty && b is { HasOpenWork: true } or { IsLocalBranch: true } && ItemText.OwnUnpushed(b) > 0;
                // Bad news that is added to the text must open a done item again. The daily work in the local branch is no such news.
                var tip = string.Concat(kind is TodoKind.DroppedCommits or TodoKind.SubmoduleUnpushed ? "" : w.Head, string.Concat(w.ModuleWork.Select(m => "|" + m.Tip)), dropped is null ? "" : "|" + dropped, w.Dirty && b?.DroppedTip is { } reset ? "|" + reset : "", local && !b!.IsLocalBranch ? "|local" : "", unknown ? "|?" : away ? "|" + w.Missing : "");
                Add(r, w.Key, kind, w.IsMain ? ItemText.MainFolder + " (" + (w.Branch ?? "no branch") + ")" : title(), why, tip, w.Work?.Total ?? 0, kind == TodoKind.StatusUnknown ? w.Work?.ReadAt : w.Work?.NewestChange,
                    busy, last, a, rank, w.Branch, w.Path, commits, w.Exists || away ? risk : null, unmerged, urgency, unpushed: local, loose: loose > 0 || dropped is not null || w.Dirty && b?.DroppedTip is not null);
            }
            var left = dropped is null ? "" : " " + (w.IsMain ? "The main folder" : "The worktree") + " moved away from " + Lost(w.DroppedCommits, [dropped, .. w.OtherDroppedTips], "no branch", w.IsMain ? null : "Removing the worktree");
            var tail = (w.ModuleWork.Count == 0 ? "" : " " + Modules(w)) + Unfinished(w) + (live is null ? "" : " " + Session(live));

            if (w is { Exists: true, Work: { IsDirty: true } work })
            {
                bool merged = b?.IsMerged == true, open = b?.Merge is MergeState.NotMerged or MergeState.Unrelated;
                bool one = work.Total == 1;
                var files = ItemText.Count(work.Total, work.Untracked == work.Total ? "new file" : "changed file");
                var why = new StringBuilder(merged ? "Merged" + Into(b!, primary) + ", but has uncommitted changes: " + files + "." : files + (w.IsMain ? " in the main folder, not committed." : ", not committed."));
                why.Append(work.NewestChange is { } n ? " The last change was " + ItemText.Age(n, _now) + "." : " The time of the last change is not known.");
                why.Append(w.IsMain ? " Discarding the changes destroys " : " Deleting the folder destroys ").Append(one ? "it." : "them.");
                if (w.StatusError is not null) why.Append(" This can be old or not complete, because the files cannot be read: ").Append(Reason(w)).Append('.');
                if (work.Remark is { } remark) why.Append(' ').Append(remark);
                if (w.ModuleWork.Count > 0) why.Append(' ').Append(Modules(w));
                why.Append(Unfinished(w));
                int commits = 0;
                if (b is null)
                {
                    commits = w.UniqueCommits;
                    if (commits > 0) why.Append(" It also has ").Append(ItemText.Count(commits, "commit")).Append(commits == 1 ? " that is on no branch." : " that are on no branch.");
                }
                else if (open)
                {
                    commits = ItemText.OwnUnpushed(b);
                    why.Append(commits > 0 ? " The branch also has " + ItemText.Count(commits, "commit") + (commits == 1 ? " that is" : " that are") + " only on this computer." : " The branch was pushed, but is not merged.");
                }
                else if (b.Merge == MergeState.Checking) why.Append(" The app still checks if the branch is merged.");
                else if (b is { IsLocalBranch: true, Unpushed: > 0 })
                {
                    commits = b.Unpushed;
                    why.Append(" The branch also has ").Append(ItemText.Count(commits, "commit")).Append(commits == 1 ? " that is" : " that are").Append(" not pushed.");
                }
                why.Append(left);
                // A reset without "--hard" puts the work of the commits back into the files, thus this is one item and not two.
                if (b?.DroppedTip is { } removed) why.Append(" A reset or rebase removed ").Append(Lost(b.DroppedCommits, [removed, .. b.OtherDroppedTips], "no other branch", null, " from the branch")).Append(b.DroppedCommits > 1 ? " Their changes can be in these files." : " Its changes can be in these files.");
                if (live is not null) why.Append(' ').Append(Session(live));
                Item(w.IsMain ? TodoKind.MainUncommitted : TodoKind.WorktreeUncommitted, why.ToString(), commits, merged ? 1 : 0, open);
                return;
            }
            var status = !unknown ? "" : w.StatusError is null ? " The folder was not read yet, so it is not known if it has uncommitted files."
                : " The uncommitted files of this folder cannot be read: " + Reason(w) + "." + (w.Work is { } old && old.ReadAt != default ? " The app found none " + ItemText.Age(old.ReadAt, _now) + "." : "");
            if (loose > 0)
            {
                bool one = loose == 1;
                var them = one ? "it" : "them";
                Item(TodoKind.DetachedCommits, (!w.Exists ? Gone(w) + " Its " + ItemText.Count(loose, "commit") + (one ? " is" : " are") + " on no branch, and git deletes " + them + " later."
                    : ItemText.Count(loose, "commit") + (one ? " that is" : " that are") + " on no branch." + (last is null ? "" : " The last change was " + ItemText.Age(last, _now) + ".")
                        + (w.IsMain ? " After a switch to a branch nothing leads to " + them + ", and git deletes " + them + " later." : " Removing the worktree loses " + them + "."))
                    + left + status + tail, loose);
            }
            else if (dropped is not null) Item(TodoKind.DroppedCommits, ((w.Exists ? "" : Gone(w)) + left + status + tail).TrimStart(), Math.Max(1, w.DroppedCommits));
            else if (away)
                Item(TodoKind.WorktreeUnreachable, Gone(w) + (w.Missing == WorktreeMissing.NoGitFile ? " Work that is not committed can be there." : " It is not known if it has uncommitted files.") + Lock(w) + tail,
                    urgency: w.Missing == WorktreeMissing.NoGitFile ? null : Urgency.NotMerged);
            else if (unknown) Item(TodoKind.StatusUnknown, (status + tail).TrimStart());
            else if (w.ModuleWork.Count > 0)
                Item(TodoKind.SubmoduleUnpushed, Modules(w) + (w.IsMain ? " A push of this repository does not push them." : " Removing the worktree destroys them.") + Unfinished(w) + (live is null ? "" : " " + Session(live)), w.ModuleWork.Sum(m => m.Commits));
            // After a reset the log of the worktree is the last trace of the commits.
            else if (w.IsMain || b?.DroppedTip is not null) return;
            else if (!w.Exists) Item(TodoKind.CleanupMissingFolder, Gone(w) + " Git still lists the worktree." + (w.Branch is null ? "" : " The branch " + w.Branch + " stays when you remove the entry.") + Lock(w));
            else if (busy || w.Work is null || w.Operation != GitOperation.None) return;
            else
            {
                var since = last is null ? "" : " The last change was " + ItemText.Age(last, _now) + ".";
                if (b?.IsMerged == true) Item(TodoKind.CleanupMergedWorktree, "The branch is merged" + Into(b, primary) + " and the folder has no uncommitted changes." + since + Removal(w) + Lock(w));
                else if (w.Branch is null || b?.Merge == MergeState.NoCommits) Item(TodoKind.CleanupIdleWorktree, "No uncommitted changes and no own commits." + since + Removal(w) + Lock(w));
            }
        }

        /// <param name="twin">Another branch with the same last commit.</param>
        void Branch(RepoView r, BranchInfo b, WorktreeInfo? w, string? primary, string? twin)
        {
            var a = r.For(b.Key);
            var live = w is { Exists: true } ? _liveAt.GetValueOrDefault(PathNorm.Key(w.Path)) : null;
            bool empty = b.Merge == MergeState.NoCommits, open = b.Merge is MergeState.NotMerged or MergeState.Unrelated;
            // Without own commits the tip is a commit of somebody else. The app sees all branches of a new repository for the first time, so "first seen" is not a sign of work.
            var last = Latest(open ? b.TipDate : null, a.LastAgentActivity, b.CreatedSource == DateSource.FirstSeen ? null : b.CreatedAt);
            bool busy = live is not null || IsRecent(last);
            void Item(TodoKind kind, string why, int commits, int rank = 0, string? tip = null, string? part = null) =>
                Add(r, b.Key, kind, b.Name, why, tip ?? b.Tip, 0, null, busy, last, a, rank, b.Name, w?.Path, commits, unmerged: open, unpushed: kind == TodoKind.LocalBranchUnpushed || open && ItemText.OwnUnpushed(b) > 0, loose: kind == TodoKind.DroppedCommits, part: part);

            int local = ItemText.OwnUnpushed(b), all = Math.Max(b.Ahead, local);
            if (b.DroppedTip is { } dropped)
            {
                Item(TodoKind.DroppedCommits, "A reset or rebase removed " + Lost(b.DroppedCommits, [dropped, .. b.OtherDroppedTips], "no other branch", b.IsLocalBranch ? null : "Deleting the branch", " from the branch")
                    + (!open ? "" : " The branch also has " + ItemText.Count(all, "commit") + (all == 1 ? " that is" : " that are") + " not merged" + (local == 0 ? "." : local == all ? ", only on this computer." : ", " + local.ToString(CultureInfo.InvariantCulture) + " of them only on this computer."))
                    + (w is { Exists: true } ? Unfinished(w) : "") + (live is null ? "" : " " + Session(live)), Math.Max(1, b.DroppedCommits), tip: open ? dropped + "|" + b.Tip : dropped);
                // The commits that a push would save are another matter, thus another item.
                if (b is not { IsLocalBranch: true, Unpushed: > 0 }) return;
            }

            if (empty)
            {
                if (w is null && b.WorktreeId is null && !busy && !IsRecent(b.CreatedAt))
                    Item(TodoKind.CleanupEmptyBranch, "The branch has no own commits." + (b.CreatedAt is null || b.CreatedSource == DateSource.FirstSeen ? "" : " It was created " + ItemText.Age(b.CreatedAt, _now) + ".") + " You can delete it.", 0);
                return;
            }
            if (b is { IsLocalBranch: true, Unpushed: > 0 and var ahead })
            {
                // The daily work makes such commits all the time, and a push soon follows. Reads of an agent and an open session say nothing about that.
                last = Latest(b.TipDate, b.MovedAt);
                if (IsRecent(last)) return;
                busy = false;
                Item(TodoKind.LocalBranchUnpushed, ItemText.Count(ahead, "commit") + " of your local branch " + (ahead == 1 ? "is not pushed, and only this computer has it." : "are not pushed, and only this computer has them.")
                    + (b.TipDate is null ? "" : " The last commit was " + ItemText.Age(b.TipDate, _now) + ".") + (b.RemoteCopyAt is { } sent ? " The branch was pushed or fetched last on " + ItemText.Date(sent) + "." : ""), ahead, part: b.DroppedTip is null ? null : "unpushed");
            }
            if (!open) return;

            string into = (b.ComparedWith ?? primary) is { } to ? " into " + to : "";
            var why = new StringBuilder();
            if (local == 0)
                why.Append(ItemText.Count(all, "commit")).Append(all == 1 ? " was pushed, but is" : " were pushed, but are").Append(" not merged").Append(into).Append('.');
            else if (local < all)
                why.Append(ItemText.Count(all, "commit")).Append(" are not merged, and ").Append(local.ToString(CultureInfo.InvariantCulture)).Append(" of them ").Append(local == 1 ? "is" : "are").Append(" only on this computer.");
            else
                why.Append(ItemText.Count(local, "commit")).Append(", not merged and only on this computer.");
            if (b.TipDate is not null) why.Append(" The last commit was ").Append(ItemText.Age(b.TipDate, _now)).Append('.');
            if (local > 0 && twin is not null) why.Append(" The branch ").Append(twin).Append(" has the same last commit.");
            // A branch that starts on this one also has the commits, and the snapshot does not tell that.
            else if (local > 0) why.Append(" Deleting the branch destroys ").Append(local == 1 ? "it, if no other branch or tag has it." : "them, if no other branch or tag has them.");
            // Not the time of the last fetch: a fetch keeps the copy here when the branch is deleted on the server.
            else why.Append(b.RemoteCopyAt is { } copied ? " The branch was pushed or fetched last on " + ItemText.Date(copied) + "." : "").Append(" The app does not know if the server still has ").Append(all == 1 ? "it." : "them.");
            if (b.UpstreamGone && local > 0) why.Append(" Its branch on the remote was deleted, or it was never pushed.");
            if (b.Merge == MergeState.Unrelated) why.Append(" It has no common history with ").Append(primary ?? "the local branches").Append('.');
            else if (b.Conflicts == true) why.Append(" Merging it").Append(primary is null ? "" : " into " + primary).Append(" gives conflicts.");
            if (w is { Exists: true }) why.Append(Unfinished(w));
            if (live is not null) why.Append(' ').Append(Session(live));
            // A branch without a worktree is easier to forget, so it goes first.
            Item(local > 0 ? TodoKind.BranchUnpushed : TodoKind.BranchNotMerged, why.ToString(), local > 0 ? local : all, w is { Exists: true } ? 1 : 0);
        }

        // ---------- folders that no repository lists ----------

        void Orphan(OrphanFolder o)
        {
            var key = PathNorm.Key(o.Path);
            if (key.Length == 0 || !_known.Add(key)) return;
            var target = PathNorm.Key(o.GitDirTarget);
            var repo = target.Length == 0 ? null : _repos.FirstOrDefault(r => PathNorm.Key(r.Snapshot.CommonDir) is { Length: > 0 } c && PathNorm.IsUnder(target, c));
            string name = repo?.Config.DisplayName ?? "";
            if (repo is null && PathNorm.Native(o.GitDirTarget) is { Length: > 0 } native && native.IndexOf(@"\.git", StringComparison.OrdinalIgnoreCase) is > 0 and var i) name = native[(native.LastIndexOf('\\', i - 1) + 1)..i];
            var live = _live.FirstOrDefault(s => PathNorm.IsUnder(PathNorm.Key(s.Folder), key))?.Agent;
            var row = _agentWorktrees[key].MaxBy(x => x.CreatedAt);
            var why = o.Reason.Trim().TrimEnd('.');
            why = (why.Length == 0 ? "git does not list this folder any more" : why) + ". Git tools do not show the files in it." + (o.LastWrite is null ? "" : " The last change was " + ItemText.Age(o.LastWrite, _now) + ".")
                + " Deleting the folder destroys work that is not committed." + (live is null ? "" : " " + Session(live));
            var a = o.Agent is null ? ItemAttribution.None : FromPlace(o.Agent, "The folder is in the place where " + AgentIds.DisplayName(o.Agent) + " keeps its worktrees.");
            Add(repo?.Config.Id ?? "", name, ItemKeys.Orphan(o.Path), TodoKind.OrphanFolder, ItemText.FolderTitle(o.Path, name), why, "", 0, o.LastWrite, live is not null || IsRecent(o.LastWrite), o.LastWrite, a, path: o.Path, risk: row?.DeletionRisk);
        }

        static ItemAttribution FromPlace(string agent, string text) => new()
        {
            Creator = new(agent, ClaimLevel.Probable, null, null, null), Evidence = [new(agent, true, 85, "E4", text, null, null)]
        };

        // ---------- items ----------

        void Add(RepoView r, string itemKey, TodoKind kind, string title, string why, string tip, int files, DateTimeOffset? newest, bool busy, DateTimeOffset? last, ItemAttribution a,
            int rank = 0, string? branch = null, string? path = null, int commits = 0, DateTimeOffset? risk = null, bool unmerged = false, Urgency? urgency = null, bool unpushed = false, bool loose = false, string? part = null)
        {
            // "You can delete it" needs facts of now.
            if (r.Snapshot.State != RepoState.Ok && UrgencyOf(kind, busy) == Urgency.Cleanup) return;
            Add(r.Config.Id, r.Config.DisplayName, itemKey, kind, title, why, tip, files, newest, busy, last, a, rank, branch, path, commits, risk, unmerged, urgency, unpushed, loose, part);
        }

        void Add(string repoId, string repoName, string itemKey, TodoKind kind, string title, string why, string tip, int files, DateTimeOffset? newest, bool busy, DateTimeOffset? last, ItemAttribution a,
            int rank = 0, string? branch = null, string? path = null, int commits = 0, DateTimeOffset? risk = null, bool unmerged = false, Urgency? fixedUrgency = null, bool unpushed = false, bool loose = false, string? part = null)
        {
            var urgency = fixedUrgency ?? UrgencyOf(kind, busy);
            var item = new TodoItem
            {
                RepoId = repoId, RepoName = repoName, ItemKey = itemKey, Part = part, Kind = kind, Urgency = urgency, Title = title, Why = why, Branch = branch, Path = path, Files = files, Commits = commits, Unmerged = unmerged, Unpushed = unpushed, Loose = loose,
                LastActivity = last, InProgress = busy && urgency != Urgency.Cleanup, DeletionRisk = risk, Attribution = a, Fingerprint = Fingerprint(kind, tip, files, newest)
            };
            if (_marks.TryGetValue(item.Key, out var m) && m.Fingerprint == item.Fingerprint)
                if (m.State == TodoState.Done) item = item with { State = TodoState.Done };
                else if (m.State == TodoState.Snoozed && (m.SnoozedUntil is not { } until || _now < until)) item = item with { State = TodoState.Snoozed, SnoozedUntil = m.SnoozedUntil };
            _out.Add(new(item, rank));
        }

        /// <summary>
        /// Stored with the marks of the user, so it must be the same in every run. The kind is a part of it: when the copy on the remote is
        /// deleted, the tip stays the same, but the user must see the item again.
        /// </summary>
        static string Fingerprint(TodoKind kind, string tip, int files, DateTimeOffset? newest) =>
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{kind}|{tip}|{files}|{newest?.ToUnixTimeMilliseconds()}"))), 0, 8);

        /// <summary>Commits that only a reflog has.</summary>
        /// <param name="end">What the user must not do. Null: nothing ends the reflog but its age.</param>
        /// <param name="last">The last commit of each row of lost commits.</param>
        static string Lost(int count, IReadOnlyList<string> last, string nobody, string? end, string from = "")
        {
            var them = count > 1 ? "them" : "it";
            return ItemText.Count(Math.Max(1, count), "commit") + from + ", and " + nobody + ", remote or tag has " + them + ". The last " + (last.Count == 1 ? "one is " + ItemText.ShortId(last[0]) : "ones are " + string.Join(", ", last.Take(last.Count > 4 ? 3 : last.Count - 1).Select(ItemText.ShortId)) + " and " + (last.Count > 4 ? last.Count - 3 + " more" : ItemText.ShortId(last[^1]))) + ". " + (end is null ? "Git deletes " + them + " later." : end + " destroys the last trace of " + them + ".");
        }

        static string Gone(WorktreeInfo w) => w.Missing switch
        {
            WorktreeMissing.NoGitFile => "The folder is there, but its .git file is gone. Git tools do not show the files in it.",
            WorktreeMissing.NotReachable => "The folder cannot be reached now. It can be on a drive that is not connected.",
            WorktreeMissing.NetworkPath => "The folder is on another computer, and the app does not contact it.",
            _ => "The folder was deleted or moved."
        };

        static string Reason(WorktreeInfo w) => ItemText.Cut(w.StatusError!.ReplaceLineEndings(" ").Trim().TrimEnd('.'), 200);

        /// <summary>"The repository in lib has 2 commits and 1 stash that only this computer has."</summary>
        static string Modules(WorktreeInfo w)
        {
            int commits = w.ModuleWork.Sum(m => m.Commits), stashes = w.ModuleWork.Sum(m => m.Stashes);
            var names = w.ModuleWork.Take(3).Select(m => ItemText.Cut(m.Path, 60)).ToList();
            if (w.ModuleWork.Count > names.Count) names.Add((w.ModuleWork.Count - names.Count).ToString(CultureInfo.InvariantCulture) + " more");
            string[] what = [.. commits == 0 ? [] : new[] { ItemText.Count(commits, "commit") }, .. stashes == 0 ? [] : new[] { ItemText.Count(stashes, "stash", "stashes") }];
            return (w.ModuleWork.Count == 1 ? "The repository in " : "The repositories in ") + ItemText.Join(names) + (w.ModuleWork.Count == 1 ? " has " : " have ") + ItemText.Join(what) + " that only this computer has.";
        }

        /// <summary>git removes a worktree with ignored files without a question.</summary>
        static string Removal(WorktreeInfo w)
        {
            var text = " You can remove the worktree." + (w.HasSubmodules ? " It has submodules, so git removes it only with --force." : "");
            if (w.Work is { IgnoredTotal: > 0 and var n } work)
            {
                var names = work.Ignored.Take(3).Select(f => ItemText.Cut(f, 60)).ToList();
                if (names.Count > 0 && n > names.Count) names.Add((n - names.Count).ToString("#,0", CultureInfo.InvariantCulture) + " more");
                text += " The removal also deletes " + ItemText.Count(n, "ignored file or folder", "ignored files or folders") + (names.Count == 0 ? "." : ": " + ItemText.Join(names) + ".");
            }
            return text;
        }

        static string Into(BranchInfo b, string? primary) => (b.MergedInto ?? primary) is { } m ? " into " + m : "";
        static string Session(string agent) => AgentIds.DisplayName(agent) + " has an open session here.";
        static string Unfinished(WorktreeInfo w) => w.Operation == GitOperation.None ? "" : " A " + ItemText.Operation(w.Operation).ToLowerInvariant().Replace(" in progress", "") + " is not finished.";
        static string Lock(WorktreeInfo w) => !w.Locked ? "" : " It is locked" + (string.IsNullOrWhiteSpace(w.LockReason) ? "." : ": " + ItemText.Cut(w.LockReason.Trim().TrimEnd('.'), 80) + ".");

        /// <summary>Wrong dates in the future are left out. They would keep an item "in progress" for years.</summary>
        bool IsReal(DateTimeOffset? t) => t is { } x && x <= _now + TimeSpan.FromDays(1);
        bool IsRecent(DateTimeOffset? t) => IsReal(t) && _now - t < _idle;
        DateTimeOffset? Latest(params ReadOnlySpan<DateTimeOffset?> times)
        {
            DateTimeOffset? best = null;
            foreach (var t in times) if (IsReal(t) && (best is null || t > best)) best = t;
            return best;
        }
    }
}
