using AgentRepos.Core.Model;
using AgentRepos.Core.Tracking;

namespace AgentRepos.Tests.Tracking;

public sealed class TodoBuilderTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
    static DateTimeOffset Ago(double days) => Now.AddDays(-days);

    static WorkingState Dirty(int files, double? days = 12, int untracked = 0) => new() { Modified = files - untracked, Untracked = untracked, Total = files, NewestChange = days is { } d ? Ago(d) : null };
    static WorktreeInfo W(string id, string? branch, WorkingState? work = null, double created = 40, int unique = 0) =>
        new() { Id = id, Path = @"D:\work\" + id + @"\App", Branch = branch, Head = "h-" + id, Work = work ?? new(), CreatedAt = Ago(created), CreatedSource = DateSource.WorktreeFolder, UniqueCommits = unique };
    static WorktreeInfo Home(WorkingState? work = null, string? branch = "main") => new() { Id = "", Path = @"D:\src\App", IsMain = true, Branch = branch, Head = "m", Work = work ?? new() };
    static BranchInfo B(string name, MergeState merge, int ahead = 0, int unpushed = 0, double days = 12, string? worktree = null, double? created = 40) => new()
    {
        Name = name, Tip = "t-" + name, TipDate = Ago(days), Merge = merge, Ahead = ahead, Unpushed = unpushed, WorktreeId = worktree, CreatedAt = created is { } c ? Ago(c) : null,
        CreatedSource = created is null ? DateSource.Unknown : DateSource.Reflog, MergedInto = merge is MergeState.Merged or MergeState.MergedBySquash ? "main" : null
    };
    static BranchInfo Local => B("main", MergeState.Integration, days: 0.1, worktree: "");

    static RepoView Repo(IEnumerable<BranchInfo> branches, IEnumerable<WorktreeInfo> worktrees, RepoState state = RepoState.Ok, IReadOnlyDictionary<string, ItemAttribution>? by = null) =>
        new(new() { Id = "r", Path = @"D:\src\App" }, new() { RepoId = "r", Path = @"D:\src\App", CommonDir = @"D:\src\App\.git", State = state, LocalBranches = ["main"], Branches = [Local, .. branches], Worktrees = [.. worktrees] },
            by ?? new Dictionary<string, ItemAttribution>());

    static IReadOnlyList<TodoItem> Build(RepoView r, IReadOnlyList<LiveSession>? live = null, IReadOnlyList<AgentWorktreeRow>? registry = null, IReadOnlyDictionary<string, TodoMark>? marks = null, IReadOnlyList<OrphanFolder>? orphans = null, DateTimeOffset? now = null) =>
        TodoBuilder.Build([r], orphans ?? [], live ?? [], registry ?? [], marks ?? new Dictionary<string, TodoMark>(), TimeSpan.FromHours(24), now ?? Now);

    [Fact]
    public void Forgotten_files_are_the_first_item_and_say_what_can_be_lost()
    {
        var i = Assert.Single(Build(Repo([B("feat/x", MergeState.NotMerged, 0, 0, worktree: "w")], [Home(), W("w", "feat/x", Dirty(7))])));
        Assert.Equal((TodoKind.WorktreeUncommitted, Urgency.AtRisk, "feat/x", 7, false), (i.Kind, i.Urgency, i.Title, i.Files, i.InProgress));
        Assert.StartsWith("7 changed files, not committed. The last change was 12 days ago. Deleting the folder destroys them.", i.Why);
        Assert.Equal((@"D:\work\w\App", "feat/x", "r|worktree:w", Ago(12)), (i.Path, i.Branch, i.Key, i.LastActivity));
    }

    [Fact]
    public void Dirty_worktree_and_its_unpushed_branch_are_one_item()
    {
        var r = Repo([B("feat/x", MergeState.NotMerged, 3, 3, worktree: "w")], [Home(), W("w", "feat/x", Dirty(1))]);
        var i = Assert.Single(Build(r));
        Assert.Equal("1 changed file, not committed. The last change was 12 days ago. Deleting the folder destroys it. The branch also has 3 commits that are only on this computer.", i.Why);
        Assert.Equal(3, i.Commits);
        // The same with a clean worktree: the branch is the item.
        i = Assert.Single(Build(Repo([B("feat/x", MergeState.NotMerged, 3, 3, worktree: "w")], [Home(), W("w", "feat/x")])));
        Assert.Equal((TodoKind.BranchUnpushed, "branch:feat/x", @"D:\work\w\App"), (i.Kind, i.ItemKey, i.Path));
        Assert.Equal("3 commits, not merged and only on this computer. The last commit was 12 days ago. Deleting the branch destroys them, if no other branch or tag has them.", i.Why);
    }

    [Fact]
    public void Branch_with_a_twin_is_not_the_only_place_of_its_commits()
    {
        var items = Build(Repo([B("one", MergeState.NotMerged, 1, 1), B("two", MergeState.NotMerged, 1, 1) with { Tip = "t-one" }], [Home()]));
        Assert.Equal(["The branch two has the same last commit.", "The branch one has the same last commit."], items.OrderBy(i => i.Title).Select(i => i.Why[(i.Why.LastIndexOf(". ", StringComparison.Ordinal) + 2)..]));
        Assert.All(items, i => Assert.DoesNotContain("destroys", i.Why));
    }

    [Fact]
    public void Merged_branch_with_uncommitted_files_is_still_at_risk()
    {
        var i = Assert.Single(Build(Repo([B("feat/x", MergeState.MergedBySquash, 2, 2, worktree: "w")], [Home(), W("w", "feat/x", Dirty(4, untracked: 4))])));
        Assert.Equal((TodoKind.WorktreeUncommitted, Urgency.AtRisk, 0), (i.Kind, i.Urgency, i.Commits));
        Assert.StartsWith("Merged into main, but has uncommitted changes: 4 new files.", i.Why);
    }

    [Fact]
    public void Only_deletions_have_no_date()
    {
        var i = Assert.Single(Build(Repo([], [Home(), W("w", null, Dirty(2, null))])));
        Assert.Contains("The time of the last change is not known.", i.Why);
        Assert.Equal((Urgency.AtRisk, "w"), (i.Urgency, i.Title));
    }

    [Fact]
    public void Work_that_changed_in_the_idle_period_is_in_progress()
    {
        BranchInfo b = B("feat/x", MergeState.NotMerged, 1, 1, worktree: "w");
        Assert.Equal((Urgency.NotMerged, true), Build(Repo([b], [Home(), W("w", "feat/x", Dirty(7, 0.5))])).Select(i => (i.Urgency, i.InProgress)).Single());
        // The files are old, but the branch got a commit
        Assert.True(Build(Repo([b with { TipDate = Ago(0.2) }], [Home(), W("w", "feat/x", Dirty(7))])).Single().InProgress);
        // An agent worked there through commands
        var by = new Dictionary<string, ItemAttribution> { ["worktree:w"] = new() { LastAgentActivity = Ago(0.3) } };
        Assert.True(Build(Repo([b], [Home(), W("w", "feat/x", Dirty(7))], by: by)).Single().InProgress);
        Assert.True(Build(Repo([B("y", MergeState.NotMerged, 1, 1, days: 0.1)], [Home()])).Single() is { InProgress: true, Urgency: Urgency.NotMerged, Kind: TodoKind.BranchUnpushed });
    }

    [Fact]
    public void Live_session_counts_only_for_the_innermost_worktree()
    {
        var inner = W("in", "feat/x", Dirty(2)) with { Path = @"D:\src\App\.claude\worktrees\in" };
        var r = Repo([B("feat/x", MergeState.NotMerged, worktree: "in")], [Home(Dirty(3)), inner]);
        var items = Build(r, [new(AgentIds.Claude, "s", null, "/d/src/app/.claude/worktrees/in/src", false, Ago(3))]);
        Assert.Equal([(TodoKind.MainUncommitted, false), (TodoKind.WorktreeUncommitted, true)], items.Select(i => (i.Kind, i.InProgress)));
        Assert.EndsWith("Claude has an open session here.", items[1].Why);
        Assert.DoesNotContain(Build(r, [new(AgentIds.Claude, "s", null, @"D:\src\App2", false, Now)]), i => i.InProgress);
    }

    [Fact]
    public void Date_in_the_future_does_not_hide_the_work()
    {
        var i = Assert.Single(Build(Repo([], [Home(), W("w", null, Dirty(2, -400))])));
        Assert.Equal((Urgency.AtRisk, false), (i.Urgency, i.InProgress));
    }

    [Fact]
    public void First_seen_is_not_activity()
    {
        var b = B("feat/x", MergeState.NotMerged, 1, 1) with { CreatedAt = Now, CreatedSource = DateSource.FirstSeen };
        Assert.Equal((Urgency.AtRisk, false), Build(Repo([b], [Home()])).Select(i => (i.Urgency, i.InProgress)).Single());
    }

    [Fact]
    public void Order_is_by_what_is_lost()
    {
        var r = Repo(
        [
            B("pushed", MergeState.NotMerged, 5, 0), B("small", MergeState.NotMerged, 1, 1), B("big", MergeState.NotMerged, 9, 9), B("open", MergeState.NotMerged, 30, 30, worktree: "clean"),
            B("done", MergeState.Merged, worktree: "done"), B("done2", MergeState.Merged, worktree: "done2"), B("dirty", MergeState.NotMerged, 1, 1, worktree: "dirty"), B("busy", MergeState.NotMerged, 1, 1, worktree: "busy")
        ],
        [
            Home(Dirty(50)), W("done", "done", Dirty(80)), W("dirty", "dirty", Dirty(2)), W("clean", "open"), W("done2", "done2"), W("detached", null, unique: 2), W("busy", "busy", Dirty(5, 0.1)),
            W("gone", null) with { Exists = false, Work = null }, W("idle", null)
        ]);
        r = r with { Snapshot = r.Snapshot with { Stashes = [new(0, "s1", Ago(100), "WIP on main", "main")], Hidden = [new("refs/codex/snapshots/1", "h1", Ago(30), "Save", 2)] } };
        var items = Build(r, orphans: [new(@"C:\Users\me\.codex\worktrees\x\App", AgentIds.Codex, @"D:\src\App\.git\worktrees\x", Ago(60), "The repository does not list this folder")]);
        Assert.Equal(
        [
            "WorktreeUncommitted dirty", "WorktreeUncommitted done", "DetachedCommits detached", "HiddenSnapshot Save", "OrphanFolder x", "BranchUnpushed big", "BranchUnpushed small", "BranchUnpushed open",
            "MainUncommitted Main folder (main)", "Stash WIP on main", "WorktreeUncommitted busy", "BranchNotMerged pushed", "CleanupMergedWorktree done2", "CleanupMissingFolder gone", "CleanupIdleWorktree idle"
        ], items.Select(i => i.Kind + " " + i.Title));
        Assert.Equal((10, 2, 3), (items.Count(i => i.Urgency == Urgency.AtRisk), items.Count(i => i.Urgency == Urgency.NotMerged), items.Count(i => i.Urgency == Urgency.Cleanup)));
        Assert.Equal(items.Count, items.Select(i => i.Key).Distinct().Count());
    }

    [Fact]
    public void Each_kind_has_an_urgency_and_a_place_in_the_order()
    {
        TodoKind[] all = Enum.GetValues<TodoKind>(), harmless = [TodoKind.CleanupMergedWorktree, TodoKind.CleanupMissingFolder, TodoKind.CleanupIdleWorktree, TodoKind.CleanupEmptyBranch];
        Assert.Equal(all.Order(), TodoBuilder.Order.Order());
        Assert.Equal(harmless, all.Where(k => TodoBuilder.UrgencyOf(k, false) == Urgency.Cleanup));
        Assert.Equal([TodoKind.BranchNotMerged, TodoKind.LocalBranchUnpushed], all.Where(k => TodoBuilder.UrgencyOf(k, false) == Urgency.NotMerged));
        // Work in progress is no warning, but it never becomes clutter.
        Assert.Equal(harmless, all.Where(k => TodoBuilder.UrgencyOf(k, true) != Urgency.NotMerged));
    }

    [Fact]
    public void Commits_of_the_local_branch_that_no_remote_has_are_told_after_the_idle_time()
    {
        static RepoView Ahead(double days, WorktreeInfo? home = null, DateTimeOffset? moved = null, int unpushed = 5) =>
            Repo([], [home ?? Home()]) is var r ? r with { Snapshot = r.Snapshot with { Branches = [Local with { TipDate = Ago(days), MovedAt = moved, Unpushed = unpushed, RemoteCopyAt = Ago(20) }] } } : r;
        var i = Assert.Single(Build(Ahead(12)));
        Assert.Equal((TodoKind.LocalBranchUnpushed, Urgency.NotMerged, "branch:main", "main", 5, false, false), (i.Kind, i.Urgency, i.ItemKey, i.Title, i.Commits, i.Unmerged, i.InProgress));
        Assert.Equal("5 commits of your local branch are not pushed, and only this computer has them. The last commit was 12 days ago. The branch was pushed or fetched last on " + ItemText.Date(Ago(20)) + ".", i.Why);
        Assert.StartsWith("1 commit of your local branch is not pushed, and only this computer has it.", Build(Ahead(12, unpushed: 1)).Single().Why);
        // Another commit is a new fact, a session in the main folder is not
        Assert.NotEqual(i.Fingerprint, Build(Ahead(12) is var r ? r with { Snapshot = r.Snapshot with { Branches = [r.Snapshot.Branches[0] with { Tip = "next" }] } } : r).Single().Fingerprint);
        Assert.Equal(i.Fingerprint, Build(Ahead(12), [new(AgentIds.Claude, "s", null, @"D:\src\App", false, Now)]).Single().Fingerprint);

        // The usual work of the day: no item. A merge without a commit of its own brings old commits, and then the time of the merge counts.
        Assert.Empty(Build(Ahead(0.5))); Assert.Empty(Build(Ahead(12, moved: Ago(0.1)))); Assert.Empty(Build(Ahead(12, unpushed: 0)));
        // The main folder with uncommitted files tells about its branch
        i = Assert.Single(Build(Ahead(12, Home(Dirty(3)))));
        Assert.Equal((TodoKind.MainUncommitted, 5, false), (i.Kind, i.Commits, i.Unmerged));
        Assert.EndsWith("Discarding the changes destroys them. The branch also has 5 commits that are not pushed.", i.Why);
        Assert.DoesNotContain("pushed", Build(Ahead(12, Home(Dirty(3)), unpushed: 0)).Single().Why);
        // The commits of a branch with the same last commit are not at another place
        Assert.Equal([TodoKind.LocalBranchUnpushed, TodoKind.CleanupEmptyBranch], Build(Ahead(12) is var t ? t with { Snapshot = t.Snapshot with { Branches = [.. t.Snapshot.Branches, B("new", MergeState.NoCommits, unpushed: 5)] } } : t).Select(x => x.Kind));
    }

    [Fact]
    public void Items_of_the_same_size_start_with_the_oldest() =>
        Assert.Equal(["old", "new"], Build(Repo([B("new", MergeState.NotMerged, 2, 2, days: 5), B("old", MergeState.NotMerged, 2, 2, days: 90)], [Home()])).Select(i => i.Title));

    [Fact]
    public void Unfinished_merge_is_told()
    {
        // git detaches HEAD during a rebase, and the folder can be clean when it stops.
        var items = Build(Repo([B("done", MergeState.Merged, worktree: "c"), B("x", MergeState.NotMerged, 1, 1, worktree: "b")],
        [
            Home(Dirty(2)) with { Operation = GitOperation.CherryPick }, W("a", null, unique: 2) with { Operation = GitOperation.Rebase }, W("b", "x") with { Operation = GitOperation.Merge }, W("c", "done") with { Operation = GitOperation.Merge }
        ]));
        Assert.Equal(["A rebase is not finished.", "A merge is not finished.", "A cherry-pick is not finished."], items.Select(i => i.Why[(i.Why.LastIndexOf(". ", StringComparison.Ordinal) + 2)..]));
    }

    [Fact]
    public void Checking_is_never_called_not_merged()
    {
        var b = B("feat/x", MergeState.Checking, 3, 3, worktree: "w");
        Assert.Empty(Build(Repo([b], [Home(), W("w", "feat/x")])));
        var i = Assert.Single(Build(Repo([b], [Home(), W("w", "feat/x", Dirty(1))])));
        Assert.Contains("still checks", i.Why);
        Assert.DoesNotContain("not merged", i.Why);
    }

    [Fact]
    public void Folder_that_was_not_read_is_not_clean()
    {
        var r = Repo([B("done", MergeState.Merged, worktree: "a")], [Home() with { Work = null }, W("a", "done") with { Work = null }, W("b", null) with { Work = null }, W("new", null, created: 0.01) with { Work = null }]);
        var items = Build(r);
        // A worktree that was made now is read some seconds later. That is no warning.
        Assert.Equal([("Main folder (main)", Urgency.AtRisk), ("b", Urgency.AtRisk), ("done", Urgency.AtRisk), ("new", Urgency.NotMerged)], items.Select(i => (i.Title, i.Urgency)).OrderBy(i => i.Title, StringComparer.Ordinal));
        Assert.All(items, i => Assert.Equal((TodoKind.StatusUnknown, "The folder was not read yet, so it is not known if it has uncommitted files."), (i.Kind, i.Why)));
    }

    [Fact]
    public void Failed_status_is_told_and_gives_no_advice_to_remove_the_folder()
    {
        const string error = "Permission denied.";
        var clean = new WorkingState { ReadAt = Ago(2) };
        BranchInfo done = B("done", MergeState.Merged, worktree: "w"), empty = B("done", MergeState.NoCommits, worktree: "w");
        foreach (var b in (BranchInfo[])[done, empty])
        {
            var i = Assert.Single(Build(Repo([b], [Home(), W("w", "done", clean) with { StatusError = error }])));
            Assert.Equal((TodoKind.StatusUnknown, Urgency.AtRisk, "worktree:w", 0), (i.Kind, i.Urgency, i.ItemKey, i.Files));
            Assert.Equal("The uncommitted files of this folder cannot be read: Permission denied. The app found none 2 days ago.", i.Why);
        }
        Assert.EndsWith("cannot be read: Permission denied.", Build(Repo([done], [Home(), W("w", "done") with { StatusError = error, Work = null }])).Single().Why);
        // The branch has its own item, because this one does not tell about it.
        Assert.Equal([TodoKind.BranchUnpushed, TodoKind.StatusUnknown], Build(Repo([B("x", MergeState.NotMerged, 1, 1, worktree: "w")], [Home(), W("w", "x", clean) with { StatusError = error }])).Select(i => i.Kind));
        // Files that are known, and commits on no branch, are the worse news. The item then also tells about the failure.
        var known = Build(Repo([], [Home(Dirty(2)) with { StatusError = error }, W("w", null, clean, unique: 1) with { StatusError = error }]));
        Assert.Equal([TodoKind.DetachedCommits, TodoKind.MainUncommitted], known.Select(i => i.Kind));
        Assert.All(known, i => Assert.Contains("cannot be read: Permission denied.", i.Why));
    }

    [Fact]
    public void Failed_status_opens_a_done_item_again()
    {
        static string Print(WorktreeInfo w) => Build(Repo([], [Home(), w])).Single().Fingerprint;
        var w = W("w", null, new() { ReadAt = Ago(2) }) with { StatusError = "a" };
        Assert.Equal(Print(w), Print(w with { StatusError = "b" }));
        Assert.NotEqual(Print(w), Print(w with { Work = new() { ReadAt = Ago(1) } }));
        foreach (var x in (WorktreeInfo[])[W("w", null, Dirty(2)), W("w", null, unique: 1)]) Assert.NotEqual(Print(x), Print(x with { StatusError = "a" }));
    }

    [Theory]
    [InlineData(WorktreeMissing.NotReachable, Urgency.NotMerged, "The folder cannot be reached now. It can be on a drive that is not connected.")]
    [InlineData(WorktreeMissing.NetworkPath, Urgency.NotMerged, "The folder is on another computer, and the app does not contact it.")]
    [InlineData(WorktreeMissing.NoGitFile, Urgency.AtRisk, "The folder is there, but its .git file is gone. Git tools do not show the files in it.")]
    public void Folder_that_cannot_be_read_is_not_called_deleted(WorktreeMissing reason, Urgency urgency, string text)
    {
        var away = W("w", "done") with { Exists = false, Work = null, Missing = reason };
        var i = Assert.Single(Build(Repo([B("done", MergeState.Merged, worktree: "w")], [Home(), away])));
        Assert.Equal((TodoKind.WorktreeUnreachable, urgency, "done"), (i.Kind, i.Urgency, i.Title));
        Assert.StartsWith(text, i.Why);
        Assert.DoesNotContain("deleted", i.Why);
        // The other reason is a new fact, so a done item comes back.
        Assert.NotEqual(i.Fingerprint, Build(Repo([], [Home(), away with { Missing = reason == WorktreeMissing.NoGitFile ? WorktreeMissing.NotReachable : WorktreeMissing.NoGitFile }])).Single().Fingerprint);
        // Commits on no branch are at risk, wherever the folder is.
        i = Assert.Single(Build(Repo([], [Home(), W("w", null, unique: 2) with { Exists = false, Work = null, Missing = reason }])));
        Assert.Equal((TodoKind.DetachedCommits, Urgency.AtRisk), (i.Kind, i.Urgency));
        Assert.StartsWith(text, i.Why);
        Assert.Contains("Its 2 commits are on no branch", i.Why);
    }

    [Theory]
    [InlineData(MergeState.Merged)] [InlineData(MergeState.NoCommits)] [InlineData(MergeState.MergedBySquash)] [InlineData(MergeState.Integration)] [InlineData(MergeState.Checking)]
    public void Commits_that_a_reset_removed_are_at_risk_and_nothing_is_offered_for_cleanup(MergeState state)
    {
        // The reset is on the last commit of main, which is new. That does not mean that somebody works on this branch.
        var b = B("x", state, days: 0.01, worktree: "w") with { DroppedTip = "0123456789abcdef", DroppedCommits = 2 };
        foreach (var trees in (WorktreeInfo[][])[[Home(), W("w", "x")], [Home()], [Home(), W("w", "x") with { Exists = false, Work = null }]])
        {
            var i = Assert.Single(Build(Repo([trees.Length == 1 ? b with { WorktreeId = null } : b], trees)));
            Assert.Equal((TodoKind.DroppedCommits, Urgency.AtRisk, "branch:x", "x", 2, false), (i.Kind, i.Urgency, i.ItemKey, i.Title, i.Commits, i.Unmerged));
            Assert.StartsWith("A reset or rebase removed 2 commits from the branch, and no other branch, remote or tag has them. The last one is 0123456789. " + (state == MergeState.Integration ? "Git deletes them later." : "Deleting the branch destroys the last trace of them."), i.Why);
        }
    }

    [Fact]
    public void Removed_commits_and_open_commits_of_one_branch_are_one_item()
    {
        var b = B("x", MergeState.NotMerged, 3, 1, worktree: "w") with { DroppedTip = "0123456789abcdef", DroppedCommits = 1 };
        var i = Assert.Single(Build(Repo([b], [Home(), W("w", "x")])));
        Assert.Equal((TodoKind.DroppedCommits, true), (i.Kind, i.Unmerged));
        Assert.StartsWith("A reset or rebase removed 1 commit from the branch, and no other branch, remote or tag has it. The last one is 0123456789. Deleting the branch destroys the last trace of it. The branch also has 3 commits that are not merged, 1 of them only on this computer.", i.Why);
        // A reset without "--hard" puts the work into the files, so uncommitted files and removed commits are one item.
        var both = Assert.Single(Build(Repo([b], [Home(), W("w", "x", Dirty(4))])));
        Assert.Equal((TodoKind.WorktreeUncommitted, true), (both.Kind, both.Unmerged));
        Assert.Contains("A reset or rebase removed 1 commit from the branch, and no other branch, remote or tag has it. The last one is 0123456789. Git deletes it later. Its changes can be in these files.", both.Why);
        Assert.NotEqual(both.Fingerprint, Assert.Single(Build(Repo([b with { DroppedTip = null }], [Home(), W("w", "x", Dirty(4))]))).Fingerprint);
        // Done is for these removed commits. The tip counts only as long as it has work of its own.
        string Print(BranchInfo x) => Build(Repo([x], [Home()])).Single().Fingerprint;
        Assert.NotEqual(Print(b), Print(b with { Tip = "other" }));
        Assert.NotEqual(Print(b), Print(b with { DroppedTip = "ffff" }));
        Assert.Equal(Print(b with { Merge = MergeState.Merged }), Print(b with { Merge = MergeState.Merged, Tip = "other" }));
        // Losses of more than one time: one branch for the last commit does not keep the others
        string Why(params string[] others) => Build(Repo([b with { DroppedCommits = 9, OtherDroppedTips = others }], [Home()])).Single().Why;
        Assert.Contains("The last ones are 0123456789 and aaaa.", Why("aaaa"));
        Assert.Contains("The last ones are 0123456789, aaaa, bbbb and cccc.", Why("aaaa", "bbbb", "cccc"));
        Assert.Contains("The last ones are 0123456789, aaaa, bbbb and 2 more.", Why("aaaa", "bbbb", "cccc", "dddd"));
    }

    [Fact]
    public void A_local_branch_after_a_reset_still_tells_that_it_is_not_pushed()
    {
        var r = Repo([], [Home()]);
        var main = B("main", MergeState.Integration, unpushed: 3, worktree: "") with { DroppedTip = "0123456789abcdef", DroppedCommits = 2 };
        IReadOnlyList<TodoItem> Items(BranchInfo b, params (string Key, string Print)[] done) => Build(r with { Snapshot = r.Snapshot with { Branches = [b] } }, marks: done.ToDictionary(d => d.Key, d => new TodoMark(d.Print, TodoState.Done, null)));
        var items = Items(main);
        Assert.Equal([(TodoKind.DroppedCommits, "r|branch:main", false, true), (TodoKind.LocalBranchUnpushed, "r|branch:main|unpushed", true, false)], items.Select(i => (i.Kind, i.Key, i.Unpushed, i.Loose)));
        Assert.All(items, i => Assert.Equal("branch:main", i.ItemKey)); // the key of the dialog
        // The user can close each of them.
        Assert.Equal([TodoState.Done, TodoState.Open], Items(main, (items[0].Key, items[0].Fingerprint)).Select(i => i.State));
        Assert.Equal([TodoState.Open, TodoState.Done], Items(main, (items[1].Key, items[1].Fingerprint)).Select(i => i.State));
        Assert.Equal("r|branch:main", Assert.Single(Items(main with { DroppedTip = null })).Key);
    }

    [Fact]
    public void An_item_with_files_tells_which_commits_its_text_names()
    {
        TodoItem One(BranchInfo? b, WorktreeInfo w) => Assert.Single(Build(Repo(b is null ? [] : [b], [Home(), w])));
        var (local, pushed) = (B("x", MergeState.NotMerged, 2, 2, worktree: "w"), B("x", MergeState.NotMerged, 2, 0, worktree: "w"));
        Assert.Equal((true, false), One(local, W("w", "x", Dirty(1))) is var a ? (a.Unpushed, a.Loose) : default);
        Assert.Equal((false, false), One(pushed, W("w", "x", Dirty(1))) is var c ? (c.Unpushed, c.Loose) : default);
        Assert.Equal((false, true), One(null, W("w", null, Dirty(1), unique: 2)) is var d ? (d.Unpushed, d.Loose) : default);
        Assert.Equal((false, true), One(pushed with { DroppedTip = "ff", DroppedCommits = 1 }, W("w", "x", Dirty(1))) is var e ? (e.Unpushed, e.Loose) : default);
        // The only copy is a new fact, also when the user closed the item.
        Assert.NotEqual(One(local, W("w", "x", Dirty(1))).Fingerprint, One(pushed, W("w", "x", Dirty(1))).Fingerprint);
    }

    [Fact]
    public void The_text_names_the_local_branch_that_is_compared() =>
        Assert.StartsWith("1 commit was pushed, but is not merged into dev.", Assert.Single(Build(Repo([B("x", MergeState.NotMerged, 1, 0) with { ComparedWith = "dev" }], [Home()]))).Why);

    [Fact]
    public void Commits_that_a_detached_worktree_left_are_at_risk()
    {
        var w = W("w", null) with { DroppedTip = "0123456789abcdef", DroppedCommits = 2 };
        var i = Assert.Single(Build(Repo([], [Home(), w])));
        Assert.Equal((TodoKind.DroppedCommits, Urgency.AtRisk, "worktree:w", 2), (i.Kind, i.Urgency, i.ItemKey, i.Commits));
        Assert.Equal("The worktree moved away from 2 commits, and no branch, remote or tag has them. The last one is 0123456789. Removing the worktree destroys the last trace of them.", i.Why);
        Assert.Equal(i.Fingerprint, Build(Repo([], [Home(), w with { Head = "other" }])).Single().Fingerprint);
        Assert.Equal(TodoKind.DroppedCommits, Build(Repo([], [Home(), w with { Exists = false, Work = null }])).Single().Kind);
        // The main folder has the same problem, but nobody removes it.
        i = Assert.Single(Build(Repo([], [Home(branch: null) with { DroppedTip = "0123456789abcdef", DroppedCommits = 1 }])));
        Assert.Equal("The main folder moved away from 1 commit, and no branch, remote or tag has it. The last one is 0123456789. Git deletes it later.", i.Why);
        // Commits from the time before the folder had a branch
        i = Assert.Single(Build(Repo([B("done", MergeState.Merged, worktree: "w")], [Home(), w with { Branch = "done" }])));
        Assert.Equal((TodoKind.DroppedCommits, "worktree:w"), (i.Kind, i.ItemKey));
        // One item per folder
        foreach (var x in (WorktreeInfo[])[w with { Work = Dirty(1) }, w with { UniqueCommits = 3 }, w with { StatusError = "x" }])
            Assert.Contains("moved away from 2 commits", Assert.Single(Build(Repo([], [Home(), x]))).Why);
    }

    [Fact]
    public void Cleanup_says_which_ignored_files_are_deleted_and_what_was_not_read()
    {
        static string Why(WorkingState work, bool modules = false) => Build(Repo([B("done", MergeState.Merged, worktree: "w")], [Home(), W("w", "done", work) with { HasSubmodules = modules }])).Single(i => i.Kind == TodoKind.CleanupMergedWorktree).Why;
        Assert.EndsWith("You can remove the worktree. The removal also deletes 2 ignored files or folders: .env and data/.", Why(new() { Ignored = [".env", "data/"], IgnoredTotal = 2 }));
        Assert.EndsWith("The removal also deletes 1 ignored file or folder: .env.", Why(new() { Ignored = [".env"], IgnoredTotal = 1 }));
        Assert.EndsWith("The removal also deletes 1,200 ignored files or folders: a, b, c and 1,197 more.", Why(new() { Ignored = ["a", "b", "c", "d"], IgnoredTotal = 1200 }));
        Assert.EndsWith("You can remove the worktree. It has submodules, so git removes it only with --force.", Why(new(), true));
        Assert.EndsWith("You can remove the worktree.", Why(new()));
        Assert.EndsWith("The removal also deletes 1 ignored file or folder: .env.", Build(Repo([], [Home(), W("w", null, new() { Ignored = [".env"], IgnoredTotal = 1 })])).Single().Why);
    }

    [Fact]
    public void Commits_in_a_submodule_that_no_remote_has_stop_the_advice_to_remove_the_worktree()
    {
        static ModuleWork M(string path, int commits, int stashes = 0, double days = 12, string tip = "t") => new(path, tip, commits, stashes, Ago(days));
        static WorktreeInfo Lib(WorktreeInfo w, params ModuleWork[] m) => w with { HasSubmodules = true, ModuleWork = m };
        var r = Repo([B("done", MergeState.Merged, worktree: "w")], [Home(), Lib(W("w", "done"), M("lib", 2))]);
        var i = Assert.Single(Build(r));
        Assert.Equal((TodoKind.SubmoduleUnpushed, Urgency.AtRisk, "worktree:w", "done", 2, false), (i.Kind, i.Urgency, i.ItemKey, i.Title, i.Commits, i.Unmerged));
        Assert.Equal("The repository in lib has 2 commits that only this computer has. Removing the worktree destroys them.", i.Why);
        Assert.Equal((Urgency.NotMerged, true), Build(Repo([], [Home(), Lib(W("w", null), M("lib", 2, days: 0.1))])).Select(x => (x.Urgency, x.InProgress)).Single());
        // The main folder stays, but a push of its branch leaves the commits here
        i = Assert.Single(Build(Repo([], [Lib(Home(), M("lib", 1, 1), M("ext/a", 0, 1), M("b", 1), M("c", 1), M("d", 1))])));
        Assert.Equal("The repositories in lib, ext/a, b and 2 more have 4 commits and 2 stashes that only this computer has. A push of this repository does not push them.", i.Why);
        // One item for each worktree. The other items tell about the commits too, and new ones open a done item again.
        foreach (var w in (WorktreeInfo[])[W("w", null, Dirty(2)), W("w", null, unique: 1), W("w", null) with { StatusError = "x" }, W("w", null) with { DroppedTip = "0123456789ab", DroppedCommits = 1 }])
        {
            var (a, b) = (Build(Repo([], [Home(), Lib(w, M("lib", 1))])).Single(), Build(Repo([], [Home(), Lib(w, M("lib", 2, tip: "u"))])).Single());
            Assert.Contains("The repository in lib has 1 commit that only this computer has.", a.Why); Assert.NotEqual(a.Fingerprint, b.Fingerprint);
        }
        // A commit in the repository around it says nothing new
        static string Print(string head, string tip) => Build(Repo([], [Lib(Home() with { Head = head }, M("lib", 1, tip: tip))])).Single().Fingerprint;
        Assert.Equal(Print("1", "t"), Print("2", "t")); Assert.NotEqual(Print("1", "t"), Print("1", "u"));
    }

    [Fact]
    public void Empty_branch_is_clutter_only_after_the_idle_time()
    {
        Assert.Empty(Build(Repo([B("new", MergeState.NoCommits, created: 0.2)], [Home()])));
        Assert.Empty(Build(Repo([B("used", MergeState.NoCommits, worktree: "w", created: 0.2)], [Home(), W("w", "used", created: 0.2)])));
        var i = Assert.Single(Build(Repo([B("old", MergeState.NoCommits, created: 9)], [Home()])));
        Assert.Equal((TodoKind.CleanupEmptyBranch, Urgency.Cleanup, "The branch has no own commits. It was created 9 days ago. You can delete it."), (i.Kind, i.Urgency, i.Why));
        Assert.Equal(TodoKind.CleanupIdleWorktree, Build(Repo([B("old", MergeState.NoCommits, worktree: "w")], [Home(), W("w", "old")])).Single().Kind);
    }

    [Fact]
    public void Cleanup_is_not_offered_where_an_agent_works()
    {
        var r = Repo([B("done", MergeState.Merged, worktree: "w")], [Home(), W("w", "done")]);
        Assert.Equal(TodoKind.CleanupMergedWorktree, Build(r).Single().Kind);
        Assert.Empty(Build(r, [new(AgentIds.Codex, "s", null, @"D:\work\w\App\src", true, Now)]));
    }

    [Fact]
    public void Missing_folder_keeps_the_item_of_the_branch()
    {
        var gone = W("w", "feat/x") with { Exists = false, Work = null };
        var items = Build(Repo([B("feat/x", MergeState.NotMerged, 2, 2, worktree: "w")], [Home(), gone]));
        Assert.Equal([TodoKind.BranchUnpushed, TodoKind.CleanupMissingFolder], items.Select(i => i.Kind));
        // Nobody works in a folder that is gone.
        items = Build(Repo([B("feat/x", MergeState.NotMerged, 2, 2, days: 0.1, worktree: "w")], [Home(), gone]));
        Assert.Equal([(TodoKind.BranchUnpushed, true), (TodoKind.CleanupMissingFolder, false)], items.Select(i => (i.Kind, i.InProgress)));
        // Commits of a detached HEAD are lost with the entry, so this is not clutter.
        var i = Assert.Single(Build(Repo([], [Home(), W("w", null, unique: 1) with { Exists = false, Work = null }])));
        Assert.Equal((TodoKind.DetachedCommits, Urgency.AtRisk), (i.Kind, i.Urgency));
        Assert.Equal("The folder was deleted or moved. Its 1 commit is on no branch, and git deletes it later.", i.Why);
    }

    [Fact]
    public void Branch_in_the_dirty_main_checkout_is_told_by_the_main_checkout()
    {
        var i = Assert.Single(Build(Repo([B("feat/x", MergeState.NotMerged, 2, 1, worktree: "")], [Home(Dirty(3), "feat/x")])));
        Assert.Equal(TodoKind.MainUncommitted, i.Kind);
        Assert.Equal("3 changed files in the main folder, not committed. The last change was 12 days ago. Discarding the changes destroys them. The branch also has 1 commit that is only on this computer.", i.Why);
    }

    [Fact]
    public void Commits_without_a_branch_in_the_main_checkout_are_told()
    {
        var main = Home(branch: null) with { Head = "h", UniqueCommits = 2, Work = new() { ReadAt = Ago(9) } };
        var i = Assert.Single(Build(Repo([], [main])));
        Assert.Equal((TodoKind.DetachedCommits, Urgency.AtRisk, "worktree:", "Main folder (no branch)", 2), (i.Kind, i.Urgency, i.ItemKey, i.Title, i.Commits));
        Assert.Equal("2 commits that are on no branch. After a switch to a branch nothing leads to them, and git deletes them later.", i.Why);
        // One item when it also has uncommitted files
        i = Assert.Single(Build(Repo([], [main with { Work = Dirty(3) }])));
        Assert.Equal((TodoKind.MainUncommitted, "Main folder (no branch)", 2), (i.Kind, i.Title, i.Commits));
        Assert.EndsWith("It also has 2 commits that are on no branch.", i.Why);
        Assert.Empty(Build(Repo([], [main with { UniqueCommits = 0 }])));
    }

    [Fact]
    public void Each_open_branch_is_marked_in_exactly_one_item()
    {
        var items = Build(Repo(
        [
            B("alone", MergeState.NotMerged, 2, 2), B("pushed", MergeState.NotMerged, 2, 0, worktree: "p"), B("home", MergeState.Unrelated, 2, 0, worktree: ""), B("done", MergeState.Merged, worktree: "d"), B("check", MergeState.Checking, 1, 1, worktree: "c")
        ], [Home(Dirty(3), "home"), W("p", "pushed", Dirty(1)), W("d", "done", Dirty(1)), W("c", "check", Dirty(1)), W("x", null, unique: 2)]));
        Assert.Equal(["alone", "home", "pushed"], items.Where(i => i.Unmerged).Select(i => i.Branch!).Order());
        Assert.Contains("Main folder (home)", items.Select(i => i.Title));
        Assert.Contains("The branch was pushed, but is not merged.", items.Single(i => i.Branch == "pushed").Why);
    }

    [Fact]
    public void Pushed_branch_tells_how_old_the_facts_of_the_remote_are()
    {
        // A fetch does not remove a branch that was deleted on the server, so the time of the fetch proves nothing.
        var r = Repo([B("feat/x", MergeState.NotMerged, 5, 0) with { RemoteCopyAt = Ago(8) }], [Home()]);
        r = r with { Snapshot = r.Snapshot with { RemoteStateAsOf = Ago(3) } };
        var i = Assert.Single(Build(r));
        Assert.Equal((TodoKind.BranchNotMerged, Urgency.NotMerged, 5), (i.Kind, i.Urgency, i.Commits));
        Assert.Equal("5 commits were pushed, but are not merged into main. The last commit was 12 days ago. The branch was pushed or fetched last on " + ItemText.Date(Ago(8)) + ". The app does not know if the server still has them.", i.Why);
        Assert.Equal("1 commit was pushed, but is not merged into main. The last commit was 12 days ago. The app does not know if the server still has it.", Build(Repo([B("feat/x", MergeState.NotMerged, 1, 0)], [Home()])).Single().Why);
        Assert.StartsWith("5 commits are not merged, and 1 of them is only on this computer.", Build(Repo([B("feat/x", MergeState.NotMerged, 5, 1)], [Home()])).Single().Why);
    }

    [Fact]
    public void Failed_scan_keeps_the_work_that_is_known_but_not_the_advice_to_delete()
    {
        var r = Repo([B("x", MergeState.NotMerged, 1, 1), B("done", MergeState.Merged, worktree: "d"), B("empty", MergeState.NoCommits)],
            [Home(Dirty(3)), W("d", "done"), W("gone", null) with { Exists = false, Work = null }, W("unread", null) with { Work = null }], RepoState.Error);
        // "unread" is not a fact: the scan did not come to it.
        Assert.Equal(["Main folder (main)", "x"], Build(r).Select(i => i.Title).Order());
        // The folder of the worktree is still known, so it is no orphan, and a session in it does not count for the main folder.
        var known = Build(r with { Snapshot = r.Snapshot with { Worktrees = [Home(Dirty(3)), W("in", null, Dirty(1)) with { Path = @"D:\src\App\.claude\worktrees\in" }] } }, [new(AgentIds.Claude, "s", null, @"D:\src\App\.claude\worktrees\in", true, Now)],
            orphans: [new(@"D:\src\App\.claude\worktrees\in", null, null, Ago(5), "Listed")]);
        Assert.Equal([(TodoKind.MainUncommitted, false), (TodoKind.WorktreeUncommitted, true)], known.Where(i => i.Files > 0).Select(i => (i.Kind, i.InProgress)));
        Assert.DoesNotContain(known, i => i.Kind == TodoKind.OrphanFolder);
        // Without a git folder nothing was ever read.
        Assert.Empty(Build(r with { Snapshot = r.Snapshot with { CommonDir = "" } }));
    }

    [Fact]
    public void Repository_with_a_problem_gives_nothing() =>
        Assert.Empty(Build(Repo([B("feat/x", MergeState.NotMerged, 1, 1)], [Home(Dirty(3)), W("w", null, Dirty(1))], RepoState.Missing)));

    [Fact]
    public void Deletion_by_the_agent_application_is_found_by_path()
    {
        static AgentWorktreeRow Row(DateTimeOffset created, DateTimeOffset? risk) => new(null, AgentIds.Claude, "d:/work/w/app", null, null, null, created, "the list", risk);
        var r = Repo([], [Home(), W("w", null, Dirty(1), created: 40)]);
        // The first entry is about an earlier worktree at the same path.
        Assert.Equal(Now.AddDays(5), Build(r, registry: [Row(Ago(90), Now.AddDays(-50)), Row(Ago(40), Now.AddDays(5))]).Single().DeletionRisk);
        Assert.Null(Build(r, registry: [Row(Ago(90), Now.AddDays(-50))]).Single().DeletionRisk);
    }

    [Fact]
    public void Done_is_valid_until_the_item_changes()
    {
        var item = Build(Repo([], [Home(), W("w", null, Dirty(3))])).Single();
        Dictionary<string, TodoMark> Mark(TodoState s, DateTimeOffset? until = null) => new() { [item.Key] = new(item.Fingerprint, s, until) };
        TodoItem After(WorkingState work, Dictionary<string, TodoMark> m, DateTimeOffset? now = null) => Build(Repo([], [Home(), W("w", null, work)]), marks: m, now: now).Single();

        Assert.Equal(TodoState.Done, After(Dirty(3), Mark(TodoState.Done)).State);
        Assert.Equal(TodoState.Open, After(Dirty(4), Mark(TodoState.Done)).State);
        Assert.Equal(TodoState.Open, After(Dirty(3, 11), Mark(TodoState.Done)).State);
        Assert.Equal((TodoState.Snoozed, Now.AddDays(1)), (After(Dirty(3), Mark(TodoState.Snoozed, Now.AddDays(1))).State, After(Dirty(3), Mark(TodoState.Snoozed, Now.AddDays(1))).SnoozedUntil));
        Assert.Equal(TodoState.Open, After(Dirty(3), Mark(TodoState.Snoozed, Now.AddMinutes(-1))).State);
        Assert.Equal(TodoState.Open, After(Dirty(5), Mark(TodoState.Snoozed, Now.AddDays(1))).State);
        Assert.Equal(TodoState.Snoozed, After(Dirty(3), Mark(TodoState.Snoozed)).State);
    }

    [Fact]
    public void Fingerprint_is_stored_so_it_never_changes_between_versions()
    {
        var work = new WorkingState { Total = 3, Modified = 3, NewestChange = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero) };
        Assert.Equal("26fbeb432d682750", Build(Repo([], [Home(), W("w", null, work)])).Single().Fingerprint);
        // Pushed work that lost its copy on the remote is a new fact with the same tip.
        Assert.NotEqual(Build(Repo([B("x", MergeState.NotMerged, 2, 0)], [Home()])).Single().Fingerprint, Build(Repo([B("x", MergeState.NotMerged, 2, 2)], [Home()])).Single().Fingerprint);
    }

    [Fact]
    public void Orphan_folder_gets_its_repository_from_the_git_folder()
    {
        var items = Build(Repo([], [Home(), W("w", null)]), [new(AgentIds.Cursor, "s", null, @"C:\Users\me\.cursor\worktrees\Gone\abc\src", false, Now)], orphans:
        [
            new(@"C:\Users\me\.codex\worktrees\1a2b\App", AgentIds.Codex, "D:/src/App/.git/worktrees/x", Ago(75), "The repository does not list this folder."),
            new(@"C:\Users\me\.cursor\worktrees\Gone\abc", AgentIds.Cursor, "D:/src/Gone/.git/worktrees/abc", Ago(300), "The repository is gone"),
            new(@"D:\work\w\App", null, null, Ago(5), "Listed")
        ]).Where(i => i.Kind == TodoKind.OrphanFolder).ToList();
        Assert.Equal([("r", "App", "1a2b", Urgency.AtRisk), ("", "Gone", "abc", Urgency.NotMerged)], items.Select(i => (i.RepoId, i.RepoName, i.Title, i.Urgency)));
        Assert.StartsWith("The repository does not list this folder. Git tools do not show the files in it. The last change was 2 months ago.", items[0].Why);
        Assert.Equal((AgentIds.Codex, ClaimLevel.Probable), (items[0].Attribution.Creator!.Agent, items[0].Attribution.Creator!.Level));
    }
}
