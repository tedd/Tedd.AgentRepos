using System.Text.Json;
using AgentRepos.Core;
using AgentRepos.Core.Agents;
using AgentRepos.Core.Engine;
using AgentRepos.Core.Git;
using AgentRepos.Core.Model;
using AgentRepos.Core.Storage;
using static AgentRepos.Tests.Engine.EngineHarness;

namespace AgentRepos.Tests.Engine;

/// <summary>What the engine keeps, repeats and saves when a read fails or comes at a bad moment.</summary>
public sealed class EngineScanTests : IDisposable
{
    readonly EngineHarness _h = new();
    public void Dispose() => _h.Dispose();
    static readonly RefreshScope Refs = new(RefreshParts.Refs), Structure = new(RefreshParts.Refs | RefreshParts.Worktrees);
    static RefreshScope StatusOf(string id) => new(RefreshParts.Status, new HashSet<string> { id });
    WorktreeInfo Now(TrackerEngine e, string repo, string id) => e.GetRepo(repo)!.Snapshot.Worktrees.Single(w => w.Id == id);

    [Theory, InlineData(RepoState.Error), InlineData(RepoState.Missing)]
    public async Task Changes_of_the_closed_time_are_told_also_when_the_first_scan_fails(RepoState first)
    {
        _h.Add("r1", _h.Tree("one"));
        await _h.RunOnceAsync();
        _h.Add("r1", _h.Tree("one"), _h.Tree("two"));
        _h.Git.Broken["r1"] = first;
        await using var e = await _h.StartAsync();
        Assert.Equal(first, e.GetRepo("r1")!.Snapshot.State);
        await QuietAsync(300);
        Assert.Empty(e.Index.GetActivity("r1", 10));

        _h.Git.Broken.Clear();
        await Until(() => !_h.Notices.IsEmpty, "summary");
        Assert.Equal([ActivityKind.BranchCreated, ActivityKind.WorktreeCreated], e.Index.GetActivity("r1", 10).Select(a => a.Kind).Order());
        Assert.Equal("Changes while AgentRepos was closed", Assert.Single(_h.Notices).Title);
    }

    [Fact]
    public async Task A_failed_scan_keeps_the_data_and_is_repeated()
    {
        _h.Add("r1", _h.Tree("one", Dirty()));
        _h.Add("r2");
        _h.Sources.Add(new FakeSource(AgentIds.Claude) { ChatFolders = [_h.Dir["trees/one"]] });
        await using var e = await _h.StartAsync();
        await Until(() => _h.Monitor.Targets?.Repos.Count == 2 && e.GetConversationCounts("r1").Count == 1, "chats and targets");

        _h.Git.Broken["r1"] = RepoState.Error;
        _h.Monitor.Tell("r1", StatusOf("one"));
        await Until(() => e.GetRepo("r1")!.Snapshot.State == RepoState.Error, "failed scan");
        // Another repository changes, so that targets and chats are made again.
        _h.Change("r2", s => s with { Worktrees = [.. s.Worktrees, _h.Tree("new")] });
        _h.Monitor.Tell("r2", RefreshScope.Everything);
        await Until(() => _h.Monitor.Targets!.Repos.Any(r => r.Worktrees.Any(w => w.Id == "new")), "new targets");
        await QuietAsync(2000);
        Assert.Equal(RepoState.Error, e.GetRepo("r1")!.Snapshot.State);
        Assert.True(Now(e, "r1", "one").Dirty);
        Assert.Contains(_h.Monitor.Targets!.Repos, r => r.RepoId == "r1" && r.Worktrees.Count == 2);
        Assert.Single(e.GetConversationCounts("r1"));
        Assert.Contains(_h.Git.OrphanRoots.Last(), r => r.Contains("r1"));
        Assert.All(_h.Git.Reads.Where(r => r.Repo == "r1").Skip(1), r => Assert.True(r.Known));
        Assert.True(_h.Git.Count("r1") >= 4, "The failed scan is repeated without a change on the disk.");

        _h.Git.Broken.Clear();
        await Until(() => e.GetRepo("r1")!.Snapshot.State == RepoState.Ok, "scan that works");
        Assert.Empty(e.Index.GetActivity("r1", 10));
        await QuietAsync();
        int reads = _h.Git.Count("r1");
        await QuietAsync();
        Assert.Equal(reads, _h.Git.Count("r1"));
    }

    [Fact]
    public async Task An_exception_in_a_scan_is_repeated_too()
    {
        _h.Add("r1", _h.Tree("one", Dirty()));
        await using var e = await _h.StartAsync();
        int n = 0;
        _h.Git.BeforeRead = _ => Interlocked.Increment(ref n) == 1 ? throw new InvalidOperationException("no more handles") : Task.CompletedTask;
        _h.Monitor.Tell("r1", Refs);
        await Until(() => n >= 2 && e.GetRepo("r1")!.Snapshot.State == RepoState.Ok, "second scan");
        Assert.Equal(RefreshParts.All, _h.Git.Reads.Last().Scope.Parts);
        Assert.True(Now(e, "r1", "one").Dirty);
    }

    [Fact]
    public async Task A_status_that_failed_is_read_again_for_this_folder_only()
    {
        _h.Add("r1", _h.Tree("one"), _h.Tree("two"));
        await using var e = await _h.StartAsync();
        _h.Git.BadStatus["one"] = true;
        _h.ChangeTree("r1", "one", w => w with { Work = Dirty() });
        int before = _h.Git.Count("r1");
        _h.Monitor.Tell("r1", StatusOf("one"));
        await Until(() => _h.Git.Count("r1") >= before + 4, "some tries");
        Assert.False(Now(e, "r1", "one").KnownClean);
        Assert.Equal(1, e.Coverage.StatusUnknown);
        Assert.All(_h.Git.Reads.Skip(before), r => { Assert.Equal(RefreshParts.Status, r.Scope.Parts); Assert.Equal(["one"], r.Scope.WorktreeIds!); });

        _h.Git.BadStatus.Clear();
        await Until(() => Now(e, "r1", "one").Dirty, "status");
        Assert.True(e.Coverage.Complete);
        await QuietAsync(300);
        int reads = _h.Git.Count("r1");
        await QuietAsync();
        Assert.Equal(reads, _h.Git.Count("r1"));
    }

    [Fact]
    public async Task A_folder_without_a_status_is_read_at_once_and_only_once()
    {
        _h.Add("r1", _h.Tree("one"));
        await using var e = await _h.StartAsync(Quick with { Retry = [TimeSpan.FromMinutes(5)] });
        _h.Add("r1", _h.Tree("one"), _h.Tree("two", Dirty()));
        int before = _h.Git.Count("r1");
        _h.Monitor.Tell("r1", Structure);
        await Until(() => Now2(e)?.Dirty == true, "status of the new worktree");
        var reads = _h.Git.Reads.Skip(before).ToList();
        Assert.Equal(2, reads.Count);
        Assert.Equal(["two"], reads[1].Scope.WorktreeIds!);

        // When the read brings nothing, the next one waits. Other scans in between do not start it.
        _h.Git.BadStatus["one"] = true;
        _h.Monitor.Tell("r1", StatusOf("one"));
        await Until(() => Now(e, "r1", "one").StatusError is not null, "failed status");
        before = _h.Git.Count("r1");
        _h.Monitor.Tell("r1", Structure);
        await QuietAsync();
        Assert.Equal(before + 1, _h.Git.Count("r1"));

        static WorktreeInfo? Now2(TrackerEngine e) => e.GetRepo("r1")!.Snapshot.Worktrees.FirstOrDefault(w => w.Id == "two");
    }

    [Fact]
    public async Task After_a_restart_only_the_folders_with_an_unknown_status_are_read()
    {
        _h.Add("r1", _h.Tree("one"), _h.Tree("two"));
        _h.Git.BadStatus["one"] = true;
        await _h.RunOnceAsync();
        _h.Git.BadStatus.Clear();
        _h.ChangeTree("r1", "one", w => w with { Work = Dirty() });
        int before = _h.Git.Count("r1");
        await using var e = await _h.StartAsync(Quick with { Retry = [TimeSpan.FromMinutes(5)] });
        await Until(() => Now(e, "r1", "one").Dirty, "status");
        var reads = _h.Git.Reads.Skip(before).ToList();
        Assert.Equal(2, reads.Count);
        Assert.False(reads[0].Scope.Parts.HasFlag(RefreshParts.Status));
        Assert.Equal(["one"], reads[1].Scope.WorktreeIds!);
    }

    [Fact]
    public async Task After_a_failed_scan_the_next_start_reads_everything()
    {
        _h.Add("r1", _h.Tree("one"));
        await using (var e = await _h.StartAsync(Quick with { Retry = [TimeSpan.FromMinutes(5)] }))
        {
            _h.ChangeTree("r1", "one", w => w with { Work = Dirty() });
            _h.Git.Broken["r1"] = RepoState.Error;
            int saved = _h.Monitor.Saved;
            _h.Monitor.Tell("r1", StatusOf("one"));
            await Until(() => e.GetRepo("r1")!.Snapshot.State == RepoState.Error, "failed scan");
            // The journal position moves on, so the change is not reported again.
            await Until(() => _h.Monitor.Saved > saved + 1, "position");
        }
        _h.Git.Broken.Clear();
        int before = _h.Git.Count("r1");
        await using var again = await _h.StartAsync();
        Assert.Equal(RefreshScope.Everything, _h.Git.Reads.ElementAt(before).Scope);
        Assert.True(Now(again, "r1", "one").Dirty);
        Assert.Contains(again.Index.GetActivity("r1", 10), a => a.Kind == ActivityKind.WorktreeDirty);
    }

    [Fact]
    public async Task The_time_of_the_last_full_scan_survives_small_scans_and_restarts()
    {
        DateTimeOffset Saved()
        {
            using var i = new IndexStore(_h.Dir["data/index.db"]);
            return JsonDocument.Parse(i.LoadSnapshots()["r1"]).RootElement.GetProperty("LastFull").GetDateTimeOffset();
        }
        _h.Add("r1", _h.Tree("one"));
        var start = DateTimeOffset.UtcNow;
        await _h.RunOnceAsync();
        var first = Saved();
        Assert.True(first >= start);
        await using (var e = await _h.StartAsync())
        {
            _h.ChangeTree("r1", "one", w => w with { Work = Dirty() });
            _h.Monitor.Tell("r1", StatusOf("one"));
            await Until(() => Now(e, "r1", "one").Dirty, "status");
        }
        Assert.Equal(first, Saved());
    }

    [Fact]
    public async Task A_merge_test_never_replaces_a_newer_scan()
    {
        _h.Add("r1", _h.Tree("old"));
        _h.Change("r1", s => s with { Branches = [.. s.Branches.Select(b => b.Name == "agent/old" ? b with { Merge = MergeState.Checking } : b)] });
        var newer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int tests = 0;
        _h.Git.Resolve = async s =>
        {
            if (Interlocked.Increment(ref tests) == 1) await newer.Task;
            return s with { Branches = [.. s.Branches.Select(b => b.Merge == MergeState.Checking ? b with { Merge = MergeState.NotMerged } : b)] };
        };
        // The test ends while the result of a newer scan is published.
        _h.Attributor.Before = s => { if (s.Branches.Any(b => b.Name == "agent/new")) { newer.TrySetResult(); Thread.Sleep(300); } };
        await using var e = _h.Create();
        e.Start();
        await Until(() => tests == 1, "merge test");
        _h.Add("r1", _h.Tree("old"), _h.Tree("new"));
        _h.Monitor.Tell("r1", Structure);
        await Until(() => tests >= 1 && newer.Task.IsCompleted && !e.IsScanning("r1"), "both");
        await QuietAsync();
        Assert.Contains(e.GetRepo("r1")!.Snapshot.Branches, b => b.Name == "agent/new");
        Assert.DoesNotContain(e.GetRepo("r1")!.Snapshot.Branches, b => b.Merge == MergeState.Checking);
        Assert.DoesNotContain(e.Index.GetActivity("r1", 10), a => a.Kind is ActivityKind.BranchDeleted or ActivityKind.WorktreeRemoved);
    }

    [Fact]
    public async Task A_merge_test_that_failed_is_repeated()
    {
        _h.Add("r1", _h.Tree("one"));
        _h.Change("r1", s => s with { Branches = [.. s.Branches.Select(b => b.IsLocalBranch ? b : b with { Merge = MergeState.Checking })] });
        int tests = 0;
        _h.Git.Resolve = s => Interlocked.Increment(ref tests) switch
        {
            1 => throw new TimeoutException("git merge-tree did not finish."),
            2 => Task.FromResult(s),
            _ => Task.FromResult(s with { Branches = [.. s.Branches.Select(b => b.Merge == MergeState.Checking ? b with { Merge = MergeState.MergedBySquash } : b)] })
        };
        await using var e = await _h.StartAsync();
        await Until(() => e.GetRepo("r1")!.Snapshot.Branches.All(b => b.Merge != MergeState.Checking), "third test");
        await QuietAsync(500);
        Assert.Equal((3, 1), (tests, _h.Git.Count("r1")));
    }

    [Fact]
    public async Task A_repository_that_is_removed_during_its_scan_leaves_nothing()
    {
        _h.Add("r1");
        _h.Add("r2");
        await using var e = await _h.StartAsync();
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _h.Git.BeforeRead = id => { if (id != "r1") return Task.CompletedTask; reading.TrySetResult(); return go.Task; };
        _h.Add("r1", _h.Tree("new", Dirty()));
        _h.Monitor.Tell("r1", RefreshScope.Everything);
        await reading.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        await Until(() => e.Index.LoadSnapshots().ContainsKey("r1"), "saved state");
        e.RemoveRepo("r1");
        await Until(() => !e.Index.LoadSnapshots().ContainsKey("r1"), "removal");
        go.SetResult();
        await Until(() => e.ScansRunning == 0, "scan");
        await QuietAsync();
        Assert.Null(e.GetRepo("r1"));
        Assert.Empty(e.Index.GetActivity("r1", 10));
        Assert.Empty(e.Index.GetRefMemory("r1"));
        Assert.DoesNotContain("r1", e.Index.LoadSnapshots().Keys);
        Assert.Empty(_h.Notices);
        Assert.Equal(RepoState.Ok, e.GetRepo("r2")!.Snapshot.State);
    }

    [Fact]
    public async Task The_merge_tests_of_a_removed_repository_go_unless_the_list_has_it_twice()
    {
        _h.Add("r1");
        _h.Add("r2");
        _h.Add("r3");
        _h.Change("r3", s => s with { CommonDir = _h.Git.Disk["r2"].CommonDir });
        await using var e = await _h.StartAsync();
        IMergeCache cache = e.Index;
        string Key(string id) => PathNorm.Key(_h.Git.Disk[id].CommonDir) + "|main";
        foreach (var id in (string[])["r1", "r2"]) cache.Set(Key(id), "tip", "base", new(MergeState.NotMerged, null, null));
        await Until(() => e.Index.LoadSnapshots().Count == 3, "saved state");
        e.RemoveRepo("r1");
        await Until(() => cache.Get(Key("r1"), "tip", "base") is null, "rows of the first");
        e.RemoveRepo("r2");
        await Until(() => !e.Index.LoadSnapshots().ContainsKey("r2") && e.Index.GetRefMemory("r2").Count == 0, "removal");
        await QuietAsync(300);
        Assert.NotNull(cache.Get(Key("r2"), "tip", "base"));
        e.RemoveRepo("r3");
        await Until(() => cache.Get(Key("r3"), "tip", "base") is null, "rows of the last");
    }

    [Theory, InlineData(WorktreeMissing.Deleted), InlineData(WorktreeMissing.NotReachable), InlineData(WorktreeMissing.NoGitFile)]
    public async Task A_folder_that_is_back_is_found_without_a_change_in_the_repository(WorktreeMissing missing)
    {
        _h.Add("r1", _h.Tree("away") with { Exists = false, Missing = missing, Work = null });
        await using var e = await _h.StartAsync();
        await QuietAsync(500);
        Assert.Equal(1, _h.Git.Count("r1"));

        _h.Dir.Write("trees/away/.git", "gitdir: none");
        _h.ChangeTree("r1", "away", w => w with { Exists = true, Missing = WorktreeMissing.None, Work = Dirty() });
        await Until(() => Now(e, "r1", "away").Dirty, "uncommitted work");
        await Until(() => _h.Monitor.Targets!.Repos[0].Worktrees.Any(w => w.Id == "away"), "monitor");
        Assert.Equal(["away"], _h.Git.Reads.ElementAt(1).Scope.WorktreeIds!);
        await QuietAsync();
        Assert.Equal(2, _h.Git.Count("r1"));
    }

    [Fact]
    public async Task A_network_path_is_never_touched_and_a_folder_that_stays_missing_is_not_read_all_the_time()
    {
        // The second path does not say that it is on another computer. The engine sees it itself.
        _h.Add("r1",
            _h.Tree("net") with { Exists = false, Missing = WorktreeMissing.NetworkPath, Work = null },
            _h.Tree("unc") with { Path = @"\\server.invalid\share\unc", Exists = false, Work = null },
            _h.Tree("odd") with { Exists = false, Missing = WorktreeMissing.Deleted, Work = null });
        _h.Dir.Write("trees/net/.git", "gitdir: none");
        _h.Dir.Write("trees/odd/.git", "gitdir: none");
        await using var e = await _h.StartAsync();
        await QuietAsync(1500);
        var again = _h.Git.Reads.Skip(1).ToList();
        Assert.Equal(["odd"], Assert.Single(again).Scope.WorktreeIds!);
    }

    [Fact]
    public async Task One_repository_that_fails_does_not_stop_the_monitor_the_agents_and_the_timer()
    {
        _h.Add("r1");
        _h.Add("r2");
        var agent = new FakeSource(AgentIds.Claude);
        _h.Sources.Add(agent);
        int calls = 0;
        _h.Git.BeforeRead = r => r == "r1" && Interlocked.Increment(ref calls) <= 2 ? throw new TimeoutException("git did not finish.") : Task.CompletedTask;
        await using var e = await _h.StartAsync();
        await Until(() => _h.Monitor.Targets?.Repos.Any(r => r.RepoId == "r2") == true && !agent.Requests.IsEmpty, "targets and agents");
        await Until(() => _h.Monitor.Saved > 0, "timer");
        await Until(() => _h.Monitor.Targets!.Repos.Count == 2, "third try");
    }

    [Fact]
    public async Task The_monitor_leaves_out_only_the_folders_that_git_ignores_now()
    {
        _h.Add("r1", _h.Tree("a", Clean with { IgnoredFolders = ["bin", "src/obj"] }), _h.Tree("b"));
        string Ignored() => string.Join(',', _h.Monitor.Targets?.Repos.SingleOrDefault()?.Ignored.Select(i => i.WorktreeId + ":" + i.Folder) ?? ["no targets"]);
        await using (var e = await _h.StartAsync())
        {
            await Until(() => Ignored() == "a:bin,a:src/obj", "first status");
            _h.ChangeTree("r1", "a", w => w with { Work = Clean with { IgnoredFolders = ["src/obj"] } });
            _h.ChangeTree("r1", "b", w => w with { Work = Clean with { IgnoredFolders = ["bin"] } });
            _h.Monitor.Tell("r1", new(RefreshParts.Status, new HashSet<string> { "a" }));
            await Until(() => Ignored() == "a:src/obj", "second status");
            _h.Monitor.Tell("r1", new(RefreshParts.Status, new HashSet<string> { "b" }));
            await Until(() => Ignored() == "a:src/obj,b:bin", "status of the other worktree");
        }
        // The next start knows them before the first status.
        _h.Monitor = new();
        _h.Git.BeforeRead = _ => Task.Delay(Timeout.Infinite, TestContext.Current.CancellationToken);
        var again = _h.Create();
        again.Start();
        await Until(() => _h.Monitor.Targets is not null, "targets");
        Assert.Equal("a:src/obj,b:bin", Ignored());
    }

    [Fact]
    public async Task A_monitor_that_does_not_start_is_started_again()
    {
        _h.Add("r1");
        _h.Monitor.FailNext = 2;
        var agent = new FakeSource(AgentIds.Claude);
        _h.Sources.Add(agent);
        await using var e = await _h.StartAsync();
        await Until(() => !agent.Requests.IsEmpty, "agents");
        await Until(() => _h.Monitor.Targets?.Repos.Count == 1, "third try");
    }

    [Fact]
    public async Task Orphan_folders_are_searched_again_when_the_list_or_the_folders_change()
    {
        await using var e = await _h.StartAsync();
        await Until(() => _h.Git.OrphanRoots.Count == 1, "first search");
        Assert.All(_h.Git.OrphanRoots.Last(), r => Assert.StartsWith(_h.Dir.Path, r)); // no test reads the folders of the user
        await QuietAsync();
        Assert.Single(_h.Git.OrphanRoots);
        _h.Add("r1");
        e.Settings.Update(s => s with { Repos = [new() { Id = "r1", Path = _h.Dir["repos/r1"] }] });
        await Until(() => _h.Git.OrphanRoots.Any(l => l.Any(r => r.Contains("r1"))), "search in the new repository");
        await QuietAsync();
        int n = _h.Git.OrphanRoots.Count;
        await QuietAsync();
        Assert.Equal(n, _h.Git.OrphanRoots.Count);
        e.RefreshAll();
        await Until(() => _h.Git.OrphanRoots.Count > n, "search after a refresh");
    }

    [Fact]
    public async Task Folders_of_a_repository_that_is_off_are_not_in_the_list()
    {
        _h.Add("r1");
        _h.Add("r2");
        OrphanFolder Left(string repo) => new(_h.Dir["left/" + repo], AgentIds.Codex, _h.Dir["repos/" + repo + "/.git/worktrees/x"], null, "Git does not list it");
        _h.Git.Orphans = [Left("r1"), Left("r2"), new(_h.Dir["left/gone"], null, "D:/gone/.git/worktrees/y", null, "The repository is gone")];
        await using var e = await _h.StartAsync();
        string Names() => string.Join(' ', e.Todo.Where(t => t.Kind == TodoKind.OrphanFolder).Select(t => t.RepoName).Order());
        await Until(() => Names() == "gone r1 r2", "all folders");
        e.UpdateRepo("r1", r => r with { Monitored = false });
        await Until(() => Names() == "gone r2", "the folders without r1");
        e.UpdateRepo("r1", r => r with { Monitored = true });
        await Until(() => Names() == "gone r1 r2", "all folders again");
    }

    [Fact]
    public async Task SaveNow_saves_what_is_new_and_does_not_wait_for_a_long_write()
    {
        _h.Add("r1", _h.Tree("one"));
        await using var e = await _h.StartAsync(Quick with { Save = TimeSpan.FromHours(1) });
        await QuietAsync(300);
        _h.ChangeTree("r1", "one", w => w with { Work = Dirty(files: 7) });
        _h.Monitor.Tell("r1", StatusOf("one"));
        await Until(() => Now(e, "r1", "one").Dirty && e.ScansRunning == 0, "status");
        int saved = _h.Monitor.Saved;
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(e.SaveNow)));
        await Until(() => e.Index.LoadSnapshots().GetValueOrDefault("r1")?.Contains("\"Untracked\":7") == true, "saved"); // the call itself waits below one second
        Assert.True(_h.Monitor.Saved > saved);

        using (var other = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + _h.Dir["data/index.db"] + ";Pooling=False"))
        {
            other.Open();
            using var tx = other.BeginTransaction();
            using (var k = other.CreateCommand()) { k.CommandText = "INSERT INTO kv VALUES('test','1')"; k.ExecuteNonQuery(); }
            _h.ChangeTree("r1", "one", w => w with { Work = Dirty(files: 8) });
            _h.Monitor.Tell("r1", StatusOf("one"));
            await Until(() => Now(e, "r1", "one").Work!.Total == 8, "status");
            var t = System.Diagnostics.Stopwatch.StartNew();
            e.SaveNow();
            Assert.True(t.Elapsed < TimeSpan.FromSeconds(3), "SaveNow took " + t.Elapsed);
        }
        await Until(() => { e.SaveNow(); return e.Index.LoadSnapshots()["r1"].Contains("\"Untracked\":8"); }, "saved later");
    }

    [Fact]
    public async Task A_mark_is_not_overwritten_by_an_older_to_do_list()
    {
        _h.Add("r1", [.. Enumerable.Range(0, 60).Select(i => _h.Tree("t" + i, Dirty()))]);
        await using var e = await _h.StartAsync();
        await Until(() => e.Todo.Count >= 60, "to-do list");
        var item = e.Todo[0];
        for (int i = 0; i < 200; i++)
        {
            var want = i % 2 == 0 ? TodoState.Done : TodoState.Open;
            var other = Task.Run(e.BuildTodo, TestContext.Current.CancellationToken);
            Thread.SpinWait(i * 97 % 20_000);
            await e.MarkTodoAsync([item], want);
            await other;
            Assert.Equal(want, e.Todo.Single(x => x.Key == item.Key).State);
        }
    }

    [Fact]
    public async Task Details_show_the_commits_of_a_worktree_whose_folder_is_gone()
    {
        _h.Add("r1", _h.Tree("away") with { Branch = null, Head = Oid(7), Exists = false, Missing = WorktreeMissing.Deleted, UniqueCommits = 1, Work = null });
        await using var e = await _h.StartAsync();
        Assert.Equal(Oid(7), Assert.Single((await e.GetDetailsAsync("r1", "worktree:away", TestContext.Current.CancellationToken))!.Commits).Oid);
        _h.Git.Broken["r1"] = RepoState.Error;
        _h.Monitor.Tell("r1", Refs);
        await Until(() => e.GetRepo("r1")!.Snapshot.State == RepoState.Error, "failed scan");
        Assert.Single((await e.GetDetailsAsync("r1", "worktree:away", TestContext.Current.CancellationToken))!.Commits);
    }

    /// <summary>The monitor saves its position also while a repository is not monitored. Then nobody reports the changes of this time later.</summary>
    [Theory] [InlineData(true)] [InlineData(false)]
    public async Task Work_from_a_time_without_monitoring_is_found_also_when_the_app_closes_before_the_scan_ends(bool scanWasRunning)
    {
        _h.Add("r1", _h.Tree("a"));
        await _h.RunOnceAsync();
        void Monitored(TrackerEngine e, bool on) => e.Settings.Update(s => s with { Repos = [.. s.Repos.Select(r => r with { Monitored = on })] });
        DateTimeOffset SavedFull() { using var i = new IndexStore(_h.Dir["data/index.db"]); return JsonDocument.Parse(i.LoadSnapshots()["r1"]).RootElement.GetProperty("LastFull").GetDateTimeOffset(); }
        Assert.NotEqual(default, SavedFull());
        var e = await _h.StartAsync();
        await WatchingAsync(e);
        TaskCompletionSource first = new(), second = new(); int reads = 0;
        _h.Git.BeforeRead = _ => Interlocked.Increment(ref reads) == 1 && scanWasRunning ? first.Task : second.Task;
        if (scanWasRunning) { e.Refresh("r1"); await Until(() => reads == 1, "full scan"); }
        Monitored(e, false);
        await Until(() => SavedFull() == default, "saved without a full scan");
        Monitored(e, true);
        if (scanWasRunning) { first.SetResult(); await Until(() => reads == 2, "end of the old scan"); } // it read the folder before the work came
        _h.ChangeTree("r1", "a", w => w with { Work = Dirty() });
        await e.DisposeAsync();
        Assert.Equal(default, SavedFull());
        _h.Git.BeforeRead = null;
        await using var again = await _h.StartAsync();
        await Until(() => again.GetRepo("r1")!.Snapshot.Worktrees.Single(w => w.Id == "a").Dirty, "uncommitted work");
        await IdleAsync(again);
        again.SaveNow();
        Assert.NotEqual(default, SavedFull());
    }

    [Fact]
    public async Task What_was_not_known_when_the_app_closed_is_told_after_the_next_start()
    {
        _h.Add("r1", _h.Tree("a"), _h.Tree("b"));
        await _h.RunOnceAsync();
        void Merge(MergeState m) => _h.Change("r1", s => s with { Branches = [.. s.Branches.Select(b => b.Name == "agent/a" ? b with { Merge = m } : b)] });
        // The app closes while the merge test runs and while the files of a folder cannot be read. Twice, because the second start must not forget.
        Merge(MergeState.Checking);
        _h.Git.Resolve = _ => new TaskCompletionSource<RepoSnapshot>().Task;
        _h.Git.BadStatus["b"] = true;
        for (int i = 0; i < 2; i++)
        {
            await using var e = _h.Create();
            e.Start();
            e.Refresh("r1");
            await Until(() => e.GetRepo("r1")!.Snapshot is var s && s.Branches.Any(b => b.Merge == MergeState.Checking) && s.Worktrees.Any(w => w.StatusError is not null), "nothing is known");
        }
        Merge(MergeState.Merged);
        _h.Git.Resolve = null; _h.Git.BadStatus.Clear();
        _h.ChangeTree("r1", "b", w => w with { Work = Dirty() });
        for (int i = 0; i < 2; i++)
        {
            await using var e = await _h.StartAsync();
            e.Refresh("r1");
            await Until(() => e.Index.GetActivity("r1", 10).Count >= 2, "events");
            await WatchingAsync(e);
            Assert.Equal(["BranchMerged agent/a", "WorktreeDirty b"], e.Index.GetActivity("r1", 10).Select(a => a.Kind + " " + a.Name).Order());
        }
    }

    [Fact]
    public async Task Details_say_when_the_state_can_be_old()
    {
        _h.Add("r1", _h.Tree("a"));
        async Task<bool> Reading(TrackerEngine e) => (await e.GetDetailsAsync("r1", "worktree:a", TestContext.Current.CancellationToken))!.Reading;
        await using (var e = await _h.StartAsync())
        {
            await Until(() => _h.Monitor.Targets is not null, "targets");
            Assert.False(await Reading(e));
            var go = new TaskCompletionSource();
            _h.Git.BeforeRead = _ => go.Task;
            _h.Monitor.Tell("r1", Refs);
            Assert.True(await Reading(e));
            go.SetResult();
            await IdleAsync(e);
            Assert.False(await Reading(e));
        }
        // After a start the changes of the closed time come later than the first scan.
        await using var again = await _h.StartAsync();
        Assert.True(await Reading(again));
        await WatchingAsync(again);
        Assert.False(await Reading(again));
    }
}
