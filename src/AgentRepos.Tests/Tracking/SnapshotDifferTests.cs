using AgentRepos.Core.Model;
using AgentRepos.Core.Tracking;

namespace AgentRepos.Tests.Tracking;

public sealed class SnapshotDifferTests
{
    static readonly DateTimeOffset T = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero), Now = T.AddMinutes(1);
    static readonly Dictionary<string, ItemAttribution> Nobody = [];

    static BranchInfo B(string name, string tip = "1", MergeState merge = MergeState.NotMerged, int ahead = 1, int unpushed = 1, double born = -60, string subject = "Add the parser") => new()
    {
        Name = name, Tip = tip, TipSubject = subject, TipDate = T.AddSeconds(30), Merge = merge, Ahead = ahead, Unpushed = unpushed, CreatedAt = T.AddMinutes(born), CreatedSource = DateSource.Reflog,
        MergedInto = merge is MergeState.Merged or MergeState.MergedBySquash ? "main" : null
    };
    static WorktreeInfo W(string id, string? branch, int files = 0, string head = "1", double born = -60) => new()
    {
        Id = id, Path = @"D:\work\" + id + @"\App", Branch = branch, Head = head, CreatedAt = T.AddMinutes(born), CreatedSource = DateSource.WorktreeFolder, Work = new() { Modified = files, Total = files, NewestChange = files > 0 ? T.AddSeconds(20) : null }
    };
    static readonly WorktreeInfo Home = new() { Id = "", Path = @"D:\src\App", IsMain = true, Branch = "main", Work = new() };
    static RepoSnapshot S(IEnumerable<BranchInfo> branches, params WorktreeInfo[] worktrees) => new()
    {
        RepoId = "r", Path = @"D:\src\App", State = RepoState.Ok, ScannedAt = T, LocalBranches = ["main"], Branches = [B("main", "m", MergeState.Integration, 0, 0, -9999), .. branches], Worktrees = [Home, .. worktrees]
    };
    static IReadOnlyList<ActivityEvent> Diff(RepoSnapshot a, RepoSnapshot b, Dictionary<string, ItemAttribution>? by = null) => SnapshotDiffer.Diff(a, b, by ?? Nobody, Now);
    static string Show(IEnumerable<ActivityEvent> e) => string.Join(" | ", e.Select(x => x.Kind + " " + x.Name + (x.Detail is null ? "" : " (" + x.Detail + ")")));

    [Fact]
    public void Nothing_happened() => Assert.Empty(Diff(S([B("x")], W("w", "x", 2)), S([B("x")], W("w", "x", 2))));

    [Theory]
    [InlineData(RepoState.NotScanned, RepoState.Ok)] [InlineData(RepoState.Ok, RepoState.Missing)] [InlineData(RepoState.Error, RepoState.Ok)]
    public void Scan_that_did_not_work_is_not_a_change(RepoState before, RepoState after) =>
        Assert.Empty(Diff(S([B("x")]) with { State = before }, S([B("y")]) with { State = after }));

    [Fact]
    public void New_worktree_with_a_new_branch_gives_both_and_they_can_be_joined()
    {
        var by = new Dictionary<string, ItemAttribution>
        {
            ["branch:feat/x"] = new() { Creator = new(AgentIds.Claude, ClaimLevel.Certain, null, null, null) }, ["worktree:w"] = new() { Creator = new(AgentIds.Codex, ClaimLevel.Probable, null, null, null) }
        };
        var e = Diff(S([]), S([B("feat/x", born: 0.4) with { WorktreeId = "w", CreatedFrom = "refs/heads/main" }], W("w", "feat/x", born: 0.4)), by);
        Assert.Equal("BranchCreated feat/x (from main, in D:\\work\\w\\App) | WorktreeCreated w (Branch feat/x)", Show(e));
        Assert.Equal([(AgentIds.Claude, ClaimLevel.Certain), (AgentIds.Codex, ClaimLevel.Probable)], e.Select(x => (x.Agent, x.AgentLevel)));
        Assert.Equal((null, "feat/x"), (SnapshotDiffer.BranchOf(e[0]), SnapshotDiffer.BranchOf(e[1])));
        Assert.Equal(["branch:feat/x", "worktree:w"], e.Select(x => x.ItemKey));
        Assert.All(e, x => Assert.Equal(T.AddMinutes(0.4), x.At));
    }

    [Fact]
    public void Creation_time_from_before_the_last_scan_is_not_used()
    {
        // For example a branch that was hidden by an error, or a repository that was copied.
        Assert.Equal(Now, Diff(S([]), S([B("x", born: -500)])).Single().At);
    }

    [Fact]
    public void New_commits_are_counted()
    {
        Assert.Equal("BranchUpdated x (2 new commits: Add the parser)", Show(Diff(S([B("x", "1", ahead: 1)]), S([B("x", "2", ahead: 3, unpushed: 3)]))));
        Assert.Equal("BranchUpdated x (new last commit: Add the parser)", Show(Diff(S([B("x", "1", ahead: 3)]), S([B("x", "2", ahead: 3)]))));
        Assert.Equal("BranchUpdated x (1 new commit)", Show(Diff(S([B("x", "1")]), S([B("x", "2", ahead: 2, subject: "")]))));
    }

    [Fact]
    public void Local_branch_has_only_one_kind_of_event()
    {
        var after = S([]) with { Branches = [B("main", "m2", MergeState.Integration, 0, 0, -9999)] };
        Assert.Equal("BranchUpdated main (local branch)", Show(Diff(S([]) with { Branches = [B("main", "m", MergeState.Integration, 0, 4, -9999)] }, after)));
    }

    [Fact]
    public void Renamed_branch_is_not_deleted_and_created()
    {
        Assert.Equal("BranchRenamed new (was old)", Show(Diff(S([B("old")]), S([B("new") with { FormerNames = ["old"] }]))));
        // Without the reflog message
        Assert.Equal("BranchRenamed new (was old)", Show(Diff(S([B("old")]), S([B("new")]))));
        // Renamed, and then a commit
        Assert.Equal(["BranchRenamed", "BranchUpdated"], Diff(S([B("old")]), S([B("new", "2", ahead: 2) with { FormerNames = ["old"] }])).Select(e => e.Kind.ToString()).Order());
        // Same second, other commit: a script made two branches and one was deleted.
        Assert.Equal(["BranchCreated", "BranchDeleted"], Diff(S([B("old")]), S([B("new", "2")])).Select(e => e.Kind.ToString()).Order());
        // It is not clear which one was renamed.
        Assert.Equal(3, Diff(S([B("old"), B("old2")]), S([B("new")])).Count);
    }

    [Fact]
    public void Deleted_branch_tells_what_was_lost()
    {
        Assert.Equal("BranchDeleted x (Not merged, 1 commit only on this computer, last commit 0123456789)", Show(Diff(S([B("x", "0123456789abcdef")]), S([]))));
        Assert.Equal("BranchDeleted x (Merged into main)", Show(Diff(S([B("x", merge: MergeState.Merged)]), S([]))));
        Assert.Equal("BranchDeleted dev (local branch, last commit 0123456789)", Show(Diff(S([B("dev", "0123456789abcdef", MergeState.Integration, 0, 2)]), S([]))));
        Assert.Equal("BranchDeleted dev (local branch)", Show(Diff(S([B("dev", "0123456789abcdef", MergeState.Integration, 0, 0)]), S([]))));
    }

    [Fact]
    public void Branch_that_was_made_again_under_the_same_name_is_another_branch() =>
        Assert.Equal(["BranchCreated", "BranchDeleted"], Diff(S([B("x")]), S([B("x", "2", born: 0.5)])).Select(e => e.Kind.ToString()).Order());

    [Fact]
    public void Expired_reflog_is_not_a_change() =>
        Assert.Empty(Diff(S([B("x")]), S([B("x") with { CreatedAt = T, CreatedSource = DateSource.WorktreeFolder }])));

    [Fact]
    public void Merge_is_told_only_when_the_branch_was_not_merged_before()
    {
        Assert.Equal("BranchMerged x (Merged by squash into main)", Show(Diff(S([B("x")]), S([B("x", merge: MergeState.MergedBySquash)]))));
        foreach (var m in (MergeState[])[MergeState.MergedBySquash, MergeState.NotMerged, MergeState.Merged]) Assert.Empty(Diff(S([B("x", merge: MergeState.Checking)]), S([B("x", merge: m)])));
        Assert.Empty(Diff(S([B("x")]), S([B("x", merge: MergeState.Checking)])));
        Assert.Empty(Diff(S([B("x", merge: MergeState.NoCommits)]), S([B("x", merge: MergeState.Merged)])));
        // The user added a local branch in the settings.
        Assert.Empty(Diff(S([B("x")]), S([B("x", merge: MergeState.Merged)]) with { LocalBranches = ["main", "dev"] }));
    }

    [Theory]
    [InlineData(MergeState.NoCommits)] [InlineData(MergeState.Merged)] [InlineData(MergeState.NotMerged)] [InlineData(MergeState.Checking)]
    public void Commits_that_a_reset_removed_are_not_merged_and_not_pushed(MergeState state)
    {
        RepoSnapshot before = S([B("x", "0123456789abcdef", ahead: 2, unpushed: 2)]);
        var reset = B("x", "m", state, state == MergeState.NotMerged ? 1 : 0, 0) with { DroppedTip = "0123456789abcdef", DroppedCommits = 2 };
        var e = Diff(before, S([reset]));
        Assert.Equal("BranchUpdated x (a reset or rebase removed 2 commits, last commit 0123456789)", Show(e));
        // The last commit of the branch is now an old commit of main. Its time is not the time of the reset.
        Assert.Equal(Now, e[0].At);
        // Later work on the same branch can be merged and pushed.
        Assert.Equal("BranchUpdated x (3 new commits: Add the parser)", Show(Diff(S([reset with { Merge = MergeState.NotMerged, Ahead = 0 }]), S([reset with { Merge = MergeState.NotMerged, Tip = "n", Ahead = 3, Unpushed = 3 }]))));
        Assert.StartsWith("BranchMerged x (Merged into main", Show(Diff(S([reset with { Merge = MergeState.NotMerged }]), S([reset with { Merge = MergeState.Merged, MergedInto = "main" }]))));
    }

    [Fact]
    public void Reset_of_commits_that_another_branch_has_is_not_a_merge()
    {
        Assert.Equal("BranchUpdated x (it has no own commits any more)", Show(Diff(S([B("x", ahead: 2)]), S([B("x", "m", MergeState.NoCommits, 0, 0)]))));
        // Also in the local branch of the user, where commits are removed instead of added.
        var main = B("main", "m2", MergeState.Integration, 0, 0, -9999) with { DroppedTip = "m", DroppedCommits = 1 };
        Assert.Equal("BranchUpdated main (a reset or rebase removed 1 commit, last commit m)", Show(Diff(S([]), S([]) with { Branches = [main] })));
    }

    [Fact]
    public void Baseline_keeps_the_state_while_the_merge_is_checked()
    {
        RepoSnapshot first = S([B("x", merge: MergeState.Checking)]), open = S([B("x")]), checking = S([B("x", merge: MergeState.Checking)]), merged = S([B("x", merge: MergeState.MergedBySquash)]);
        // First scan: the result of the test is no news.
        var baseline = SnapshotDiffer.NextBaseline(null, first);
        Assert.Empty(Diff(baseline, merged));
        baseline = SnapshotDiffer.NextBaseline(SnapshotDiffer.NextBaseline(null, open), checking);
        Assert.Empty(Diff(open, checking));
        Assert.Equal("BranchMerged x (Merged by squash into main)", Show(Diff(baseline, merged)));
        Assert.Same(merged, SnapshotDiffer.NextBaseline(baseline, merged));
        // A drive that is away for a moment
        Assert.Same(open, SnapshotDiffer.NextBaseline(open, S([]) with { State = RepoState.Missing }));
        // Files that were not read yet
        var unread = SnapshotDiffer.NextBaseline(S([], W("w", null, 3)), S([], W("w", null) with { Work = null }));
        Assert.Equal(3, unread.Worktrees[1].Work!.Total);
    }

    [Fact]
    public void Push_is_told_once_and_not_for_merged_branches()
    {
        Assert.Equal("BranchPushed x (3 commits)", Show(Diff(S([B("x", ahead: 3, unpushed: 3)]), S([B("x", ahead: 3, unpushed: 0)]))));
        // The push of main also publishes the commits of merged and empty branches.
        Assert.Empty(Diff(S([B("x", merge: MergeState.Merged, unpushed: 3)]), S([B("x", merge: MergeState.Merged, unpushed: 0)])));
        Assert.Empty(Diff(S([B("x", merge: MergeState.NoCommits, unpushed: 3)]), S([B("x", merge: MergeState.NoCommits, unpushed: 0)])));
    }

    [Fact]
    public void Worktree_changes()
    {
        Assert.Equal("WorktreeRemoved w (Branch x, it had 2 changed files)", Show(Diff(S([B("x")], W("w", "x", 2)), S([B("x")]))));
        Assert.Equal("WorktreeDirty w (4 modified)", Show(Diff(S([], W("w", null)), S([], W("w", null, 4)))));
        Assert.Equal("WorktreeClean w (clean after a new commit)", Show(Diff(S([], W("w", null, 4)), S([], W("w", null, head: "2")))));
        Assert.Equal("WorktreeClean w (1 changed file is gone without a commit)", Show(Diff(S([], W("w", null, 1)), S([], W("w", null)))));
        Assert.Equal("WorktreeClean w (4 changed files are gone without a commit, there is a new stash)", Show(Diff(S([], W("w", null, 4)), S([], W("w", null)) with { Stashes = [new(0, "s", T, "WIP", null)] })));
        // Not read is not clean.
        Assert.Empty(Diff(S([], W("w", null, 4)), S([], W("w", null) with { Work = null })));
        Assert.Empty(Diff(S([], W("w", null) with { Work = null }), S([], W("w", null, 4))));
    }

    [Fact]
    public void Deleted_folder_is_told_once()
    {
        RepoSnapshot there = S([], W("w", null, 1)), gone = S([], W("w", null) with { Exists = false, Work = null, Missing = WorktreeMissing.Deleted });
        Assert.Equal("WorktreeRemoved w (the folder was deleted or moved, git still lists it, it had 1 changed file)", Show(Diff(there, gone)));
        Assert.Empty(Diff(gone, S([])));
    }

    [Theory]
    [InlineData(WorktreeMissing.NotReachable)] [InlineData(WorktreeMissing.NetworkPath)] [InlineData(WorktreeMissing.NoGitFile)]
    public void Folder_that_is_only_not_reachable_is_not_removed(WorktreeMissing reason)
    {
        RepoSnapshot there = S([], W("w", null, 1)), away = S([], W("w", null) with { Exists = false, Work = null, Missing = reason });
        Assert.Empty(Diff(there, away));
        // Back again, with one more file or without a change
        var baseline = SnapshotDiffer.NextBaseline(there, away);
        Assert.Empty(Diff(baseline, there));
        Assert.Equal("WorktreeClean w (1 changed file is gone without a commit)", Show(Diff(baseline, S([], W("w", null)))));
        // Really gone: the entry of git too, or only the folder
        Assert.Equal("WorktreeRemoved w (no branch, it had 1 changed file)", Show(Diff(baseline, S([]))));
        Assert.StartsWith("WorktreeRemoved w (the folder was deleted", Show(Diff(baseline, S([], W("w", null) with { Exists = false, Work = null, Missing = WorktreeMissing.Deleted }))));
        // It was away since the first scan.
        Assert.Equal("WorktreeRemoved w (no branch)", Show(Diff(SnapshotDiffer.NextBaseline(null, away), S([]))));
    }

    [Fact]
    public void Failed_status_is_not_a_change()
    {
        RepoSnapshot dirty = S([], W("w", null, 4)), clean = S([], W("w", null)), failed = S([], W("w", null) with { StatusError = "x" }), nothing = S([], W("w", null) with { StatusError = "x", Work = null });
        foreach (var f in (RepoSnapshot[])[failed, nothing])
        {
            Assert.Empty(Diff(dirty, f));
            Assert.Empty(Diff(f, dirty));
            var baseline = SnapshotDiffer.NextBaseline(dirty, f);
            Assert.Empty(Diff(baseline, dirty));
            Assert.Equal("WorktreeClean w (4 changed files are gone without a commit)", Show(Diff(baseline, clean)));
            Assert.Equal("WorktreeDirty w (4 modified)", Show(Diff(SnapshotDiffer.NextBaseline(clean, f), dirty)));
        }
    }

    /// <summary>For example, git cannot open one folder in the worktree.</summary>
    [Fact]
    public void A_file_in_a_list_that_is_not_complete_is_told_once()
    {
        RepoSnapshot clean = S([], W("w", null)), part = S([], W("w", null, 1) with { StatusError = "x" }), nothing = S([], W("w", null) with { StatusError = "x" });
        Assert.Equal("WorktreeDirty w (1 modified)", Show(Diff(clean, part)));
        var baseline = SnapshotDiffer.NextBaseline(clean, part);
        Assert.Empty(Diff(baseline, part));
        Assert.Empty(Diff(baseline, nothing));
        Assert.Equal("WorktreeClean w (1 changed file is gone without a commit)", Show(Diff(SnapshotDiffer.NextBaseline(baseline, nothing), clean)));
    }

    [Fact]
    public void New_commits_without_a_branch_are_told()
    {
        static WorktreeInfo D(string head, int unique) => W("w", null, head: head) with { UniqueCommits = unique };
        var e = Diff(S([], D("1111", 0)), S([], D("2222222222222222", 5)));
        Assert.Equal("WorktreeUpdated w (5 new commits on no branch, last commit 2222222222)", Show(e));
        Assert.Equal("worktree:w", e[0].ItemKey);
        Assert.Equal("WorktreeUpdated w (1 new commit on no branch, last commit 3)", Show(Diff(S([], D("2", 5)), S([], D("3", 6)))));
        // The branch was left first
        Assert.Equal("WorktreeUpdated w (1 new commit on no branch, last commit 3)", Show(Diff(S([B("x")], W("w", "x")), S([B("x")], D("3", 1)))));
        // Another commit was checked out, or a branch was deleted.
        Assert.Empty(Diff(S([], D("2", 5)), S([], D("3", 0))));
        Assert.Empty(Diff(S([], D("2", 0)), S([], D("2", 5))));
        // git works without a branch during a rebase.
        Assert.Empty(Diff(S([B("x")], W("w", "x")), S([B("x")], D("3", 4) with { Operation = GitOperation.Rebase })));
        // The main folder too
        Assert.Equal("WorktreeUpdated Main checkout (2 new commits on no branch, last commit 9)", Show(Diff(S([]), S([]) with { Worktrees = [Home with { Branch = null, Head = "9", UniqueCommits = 2 }] })));
        // A reset removed them.
        Assert.Equal("WorktreeUpdated w (it moved away from 5 commits, last commit 2)", Show(Diff(S([], D("2", 5)), S([], D("m", 0) with { DroppedTip = "2", DroppedCommits = 5 }))));
        // A switch to a branch leaves them behind too, and the next commits there do not tell it again.
        var left = W("w", "x", head: "m") with { DroppedTip = "2", DroppedCommits = 5 };
        Assert.Equal("WorktreeUpdated w (it moved away from 5 commits, last commit 2)", Show(Diff(S([B("x")], D("2", 5)), S([B("x")], left))));
        Assert.Empty(Diff(S([B("x")], left), S([B("x")], left with { Head = "n" })));
        // The user brought the newest ones back, and the older ones are no news.
        Assert.Empty(Diff(S([B("x")], left with { OtherDroppedTips = ["1"] }), S([B("x")], left with { Head = "n", DroppedTip = "1", DroppedCommits = 1 })));
    }

    [Fact]
    public void Removed_item_tells_how_to_find_commits_that_only_its_log_had()
    {
        const string tip = "0123456789abcdef";
        Assert.Equal("BranchDeleted x (No own commits, a reset or rebase removed 2 commits, last removed commit 0123456789)", Show(Diff(S([B("x", merge: MergeState.NoCommits) with { DroppedTip = tip, DroppedCommits = 2 }]), S([]))));
        Assert.Equal("BranchDeleted x (last commit fedcba9876, last removed commit 0123456789)", Show(Diff(S([B("x", "fedcba9876543210", MergeState.Checking, 1, 1) with { DroppedTip = tip }]), S([]))));
        Assert.Equal("WorktreeRemoved w (no branch, it moved away from 2 commits, last commit 0123456789)", Show(Diff(S([], W("w", null) with { DroppedTip = tip, DroppedCommits = 2 }), S([]))));
    }

    [Fact]
    public void Commits_of_a_removed_detached_worktree_can_still_be_found()
    {
        var w = W("w", null, head: "0123456789abcdef") with { UniqueCommits = 2 };
        const string expected = "WorktreeRemoved w (no branch, it had 2 commits on no branch, last commit 0123456789)";
        Assert.Equal(expected, Show(Diff(S([], w), S([]))));
        // The folder was gone before, but only the clean-up of git makes the commits unreachable.
        Assert.Equal(expected, Show(Diff(S([], w with { Exists = false, Work = null }), S([]))));
        // The user made a branch of them first.
        Assert.Equal(["BranchCreated", "WorktreeRemoved (no branch)"], Diff(S([], w), S([B("rescue", "0123456789abcdef")])).Select(e => e.Kind + (e.Kind == ActivityKind.WorktreeRemoved ? " (" + e.Detail + ")" : "")).Order());
    }

    [Fact]
    public void Id_of_a_worktree_can_be_used_again()
    {
        // Moved: the same item
        Assert.Empty(Diff(S([], W("w", null)), S([], W("w", null) with { Path = @"D:\other\App" })));
        // Removed, and a new one with the same folder name
        Assert.Equal(["WorktreeCreated", "WorktreeRemoved"], Diff(S([], W("w", null)), S([], W("w", null, born: 0.5) with { Path = @"D:\other\App" })).Select(e => e.Kind.ToString()).Order());
    }

    [Fact]
    public void Later_changes_name_the_agent_that_worked_last()
    {
        RepoSnapshot a = S([B("x", "1")]), b = S([B("x", "2", ahead: 2, unpushed: 2)]);
        ItemAttribution By(DateTimeOffset last) => new()
        {
            Creator = new(AgentIds.Claude, ClaimLevel.Certain, null, null, null), Contributors = [new(AgentIds.Claude, 5, 0, null, T.AddDays(-3), null, null), new(AgentIds.Codex, 1, 0, null, last, null, null)]
        };
        Assert.Equal((AgentIds.Codex, ClaimLevel.Probable), Diff(a, b, new() { ["branch:x"] = By(T) }).Select(e => (e.Agent, e.AgentLevel)).Single());
        // No record of the change yet: the creator is only a hint.
        Assert.Equal((AgentIds.Claude, ClaimLevel.Possible), Diff(a, b, new() { ["branch:x"] = By(T.AddDays(-1)) }).Select(e => (e.Agent, e.AgentLevel)).Single());
        Assert.Equal((null, ClaimLevel.Unknown), Diff(a, b).Select(e => (e.Agent, e.AgentLevel)).Single());
    }
}
