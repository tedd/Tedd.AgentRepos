using AgentRepos.Core.Engine;
using AgentRepos.Core.Git;
using AgentRepos.Core.Model;
using static AgentRepos.Tests.Engine.EngineHarness;

namespace AgentRepos.Tests.Engine;

/// <summary>One summary for the time when the app was closed, and a pop-up for each later change.</summary>
public sealed class EngineNoticeTests : IDisposable
{
    readonly EngineHarness _h = new();
    public void Dispose() => _h.Dispose();
    static RefreshScope StatusOf(string id) => new(RefreshParts.Status, new HashSet<string> { id });

    [Fact]
    public async Task Everything_from_the_closed_time_is_one_summary_also_when_the_scans_come_one_by_one()
    {
        foreach (var r in (string[])["r1", "r2", "r3"]) _h.Add(r, _h.Tree(r + "-a"));
        await _h.RunOnceAsync();
        // Each repository gets a branch, and later a changed file that only a status scan sees. One branch is merged, which needs a slow test.
        var closed = DateTimeOffset.UtcNow.AddSeconds(-1);
        foreach (var r in (string[])["r1", "r2", "r3"])
        {
            _h.Change(r, s => s with { Branches = [.. s.Branches, Branch("feature/" + r)] });
            _h.ChangeTree(r, r + "-a", w => w with { Work = Dirty(closed) });
        }
        _h.Change("r1", s => s with { Branches = [.. s.Branches.Select(b => b.Name == "agent/r1-a" ? b with { Tip = Oid(99), Merge = MergeState.Checking } : b)] });
        _h.Git.Resolve = async s => { await Task.Delay(1000, TestContext.Current.CancellationToken); return s with { Branches = [.. s.Branches.Select(b => b.Merge == MergeState.Checking ? b with { Merge = MergeState.MergedBySquash } : b)] }; };

        _h.Monitor.Targets = null;
        await using var e = _h.Create();
        e.Start();
        await Until(() => _h.Monitor.Targets is not null, "monitor");
        foreach (var r in (string[])["r1", "r2", "r3"]) { _h.Monitor.Tell(r, StatusOf(r + "-a")); await QuietAsync(50); }
        await Until(() => !_h.Notices.IsEmpty, "summary");
        await WatchingAsync(e);
        await QuietAsync();
        var n = Assert.Single(_h.Notices);
        // 3 new branches, 3 folders, and in r1 the new commit and the merge
        Assert.Equal(("Changes while AgentRepos was closed", "8 changes in 3 repositories."), (n.Title, n.Text));

        _h.Change("r2", s => s with { Branches = [.. s.Branches, Branch("feature/live")] });
        _h.Monitor.Tell("r2", new(RefreshParts.Refs));
        await Until(() => _h.Notices.Count == 2, "pop-up");
        Assert.Equal("New branch in r2", _h.Notices.Last().Title);
    }

    [Fact]
    public async Task A_change_after_the_start_is_never_told_as_a_change_of_the_closed_time()
    {
        _h.Add("r1", _h.Tree("early"), _h.Tree("late"));
        await _h.RunOnceAsync();
        var start = DateTimeOffset.UtcNow;
        await using var e = await _h.StartAsync(Quick with { CatchUp = TimeSpan.FromSeconds(2), CatchUpLimit = TimeSpan.FromSeconds(4) });
        // Written now, while the changes of the closed time are still collected.
        _h.ChangeTree("r1", "early", w => w with { Work = Dirty(DateTimeOffset.UtcNow) });
        _h.Monitor.Tell("r1", StatusOf("early"));
        await Until(() => _h.Notices.Count == 1, "first pop-up");
        await WatchingAsync(e);
        await Until(() => DateTimeOffset.UtcNow - start > TimeSpan.FromSeconds(5), "some time");
        // A copied file keeps its old time. This folder was not read since the start, but the change is new.
        _h.ChangeTree("r1", "late", w => w with { Work = Dirty(DateTimeOffset.UtcNow.AddYears(-1)) });
        _h.Monitor.Tell("r1", StatusOf("late"));
        await Until(() => _h.Notices.Count == 2, "second pop-up");
        Assert.All(_h.Notices, n => Assert.Equal("Uncommitted changes in r1", n.Title));
    }

    [Fact]
    public async Task A_late_report_of_the_journal_is_not_told_as_a_new_change()
    {
        _h.Add("r1", _h.Tree("one"));
        await _h.RunOnceAsync();
        await using var e = await _h.StartAsync();
        await WatchingAsync(e);
        _h.ChangeTree("r1", "one", w => w with { Work = Dirty(DateTimeOffset.UtcNow.AddHours(-1)) });
        _h.Monitor.Tell("r1", StatusOf("one"));
        await Until(() => _h.Notices.Count == 1, "summary");
        Assert.Equal("Changes while AgentRepos was closed", _h.Notices.Single().Title);
    }

    [Fact]
    public async Task A_repository_that_cannot_be_read_does_not_hold_back_the_summary()
    {
        _h.Add("r1");
        _h.Add("r2");
        await _h.RunOnceAsync();
        _h.Change("r1", s => s with { Branches = [.. s.Branches, Branch("feature/x")] });
        _h.Change("r2", s => s with { Branches = [.. s.Branches, Branch("feature/y")] });
        _h.Git.Broken["r2"] = RepoState.Missing;
        await using var e = await _h.StartAsync(Quick with { Retry = [TimeSpan.FromSeconds(3)] });
        await Until(() => _h.Notices.Count == 1, "summary");
        Assert.Equal("1 change in 1 repository.", _h.Notices.Single().Text);
        _h.Git.Broken.Clear();
        await Until(() => _h.Notices.Count == 2, "the rest");
        Assert.Equal("Changes while AgentRepos was closed", _h.Notices.Last().Title);
    }

    [Fact]
    public async Task What_is_over_when_the_pop_up_comes_is_only_in_the_activity_list()
    {
        _h.Add("r1", _h.Tree("one"));
        await using var e = await _h.StartAsync(Quick with { Notice = TimeSpan.FromSeconds(5) });
        await QuietAsync(500);
        var before = _h.Git.Disk["r1"];
        void Files(WorkingState w) { _h.ChangeTree("r1", "one", t => t with { Work = w }); _h.Monitor.Tell("r1", StatusOf("one")); }
        int Told() => e.Index.GetActivity("r1", 20).Count;
        async Task Wait(int count) { await Until(() => Told() == count, count + " entries"); }

        Files(Dirty()); await Wait(1);
        _h.Change("r1", s => s with { Branches = [.. s.Branches, Branch("agent/two", "two")], Worktrees = [.. s.Worktrees, _h.Tree("two")] });
        _h.Monitor.Tell("r1", new(RefreshParts.Refs | RefreshParts.Worktrees)); await Wait(3);
        _h.Change("r1", _ => before);
        _h.Monitor.Tell("r1", RefreshScope.Everything); await Wait(6);
        Assert.Empty(_h.Notices);
        await QuietAsync(6000);
        Assert.DoesNotContain(_h.Notices.SelectMany(n => n.Events), x => x.Kind is ActivityKind.WorktreeDirty or ActivityKind.BranchCreated or ActivityKind.WorktreeCreated);

        // What stays is told, also when the same folder had changes a moment ago.
        int old = _h.Notices.Count;
        Files(Dirty()); await Wait(7);
        _h.Change("r1", s => s with { Branches = [.. s.Branches, Branch("agent/three"), Branch("agent/four", "four")], Worktrees = [.. s.Worktrees, _h.Tree("four")] });
        _h.Monitor.Tell("r1", new(RefreshParts.Refs | RefreshParts.Worktrees)); await Wait(10);
        _h.Change("r1", s => s with { Branches = [.. s.Branches.Select(b => b.Name == "agent/three" ? b with { Name = "agent/new-name", FormerNames = ["agent/three"] } : b)] });
        _h.Monitor.Tell("r1", new(RefreshParts.Refs)); await Wait(11);
        await Until(() => _h.Notices.Count > old, "pop-up");
        Assert.Equal([ActivityKind.BranchCreated, ActivityKind.BranchRenamed, ActivityKind.WorktreeCreated, ActivityKind.WorktreeDirty], _h.Notices.Skip(old).SelectMany(n => n.Events).Select(x => x.Kind).Order());
    }

    [Fact]
    public async Task Removed_commits_are_told_also_soon_after_an_earlier_pop_up_of_the_branch()
    {
        _h.Add("r1", _h.Tree("one"));
        await _h.RunOnceAsync();
        await using var e = await _h.StartAsync();
        await WatchingAsync(e);
        async Task MoveAsync(int tip, string? lost)
        {
            _h.Change("r1", s => s with { Branches = [.. s.Branches.Select(b => b.Name == "agent/one" ? b with { Tip = Oid(tip), TipDate = DateTimeOffset.UtcNow, DroppedTip = lost, DroppedCommits = lost is null ? 0 : 2 } : b)] });
            _h.Monitor.Tell("r1", new(RefreshParts.Refs));
            await Until(() => e.GetRepo("r1")!.Snapshot.Branches.Any(b => b.Tip == Oid(tip)), "scan");
            await QuietAsync(600);
        }
        await MoveAsync(101, null);
        await MoveAsync(102, null);
        Assert.Single(_h.Notices);
        await MoveAsync(1, Oid(102));
        Assert.Equal(2, _h.Notices.Count);
        await MoveAsync(103, Oid(102));
        Assert.Equal(2, _h.Notices.Count);
    }

    [Fact]
    public void Uncommitted_changes_do_not_hide_the_commits_that_follow()
    {
        var s = new RepoSnapshot { RepoId = "r1", Path = "r1", Worktrees = [_h.Tree("one") with { Branch = null }] };
        string Key(ActivityKind k, RepoSnapshot snap) => TrackerEngine.RepeatKey(new() { RepoId = "r1", Kind = k, ItemKey = ItemKeys.Worktree("one"), Name = "one", At = DateTimeOffset.UtcNow }, snap);
        var left = s with { Worktrees = [s.Worktrees[0] with { DroppedTip = Oid(5) }] };
        Assert.Equal(3, new[] { Key(ActivityKind.WorktreeDirty, s), Key(ActivityKind.WorktreeUpdated, s), Key(ActivityKind.WorktreeUpdated, left) }.Distinct().Count());
        Assert.Equal(Key(ActivityKind.WorktreeDirty, s), Key(ActivityKind.WorktreeDirty, s));
    }

    [Fact]
    public async Task Damaged_settings_are_told_once_and_the_repository_keeps_its_id_and_its_marks()
    {
        _h.Add("r1", _h.Tree("one", Dirty(DateTimeOffset.UtcNow.AddDays(-9))));
        await using (var e = await _h.StartAsync())
        {
            await Until(() => e.Todo.Any(t => t.State == TodoState.Open), "to-do list");
            foreach (var t in e.Todo.ToList()) e.MarkTodo(t, TodoState.Done);
        }
        _h.Notices.Clear();
        File.WriteAllText(_h.Dir["data/settings.json"], "{,}");
        await using (var e = await _h.StartAsync())
        {
            await Until(() => !_h.Notices.IsEmpty, "pop-up");
            await WatchingAsync(e);
            await QuietAsync();
            var n = Assert.Single(_h.Notices);
            Assert.Equal((e.Settings.LoadProblem, "settings"), (n.Text, n.Route));
            Assert.Equal(RepoState.Ok, e.GetRepo("r1")!.Snapshot.State);
            Assert.All(e.Todo, t => Assert.Equal(TodoState.Done, t.State));
            Assert.NotEmpty(e.Todo);
        }
        _h.Notices.Clear();
        await using (var e = await _h.StartAsync()) { await WatchingAsync(e); await QuietAsync(); }
        Assert.Empty(_h.Notices);
    }

    [Fact]
    public async Task A_change_is_not_told_again_after_the_app_stops_without_saving()
    {
        _h.Add("r1");
        await using var e = await _h.StartAsync(Quick with { Save = TimeSpan.FromHours(1) });
        await QuietAsync(300);
        _h.Change("r1", s => s with { Branches = [.. s.Branches, Branch("feature/x")] });
        _h.Monitor.Tell("r1", new(RefreshParts.Refs));
        await Until(() => e.Index.GetActivity("r1", 10).Count == 1, "activity");
        await Until(() => e.Index.LoadSnapshots().GetValueOrDefault("r1")?.Contains("feature/x") == true, "saved without the timer of 30 seconds");
    }
}
