using AgentRepos.Core.Agents;
using AgentRepos.Core.Demo;
using AgentRepos.Core.Engine;
using AgentRepos.Core.Git;
using AgentRepos.Core.Model;
using AgentRepos.Core.Monitoring;
using AgentRepos.Core.Storage;
using AgentRepos.Core.Tracking;

namespace AgentRepos.Tests.Engine;

/// <summary>The engine with invented repositories and agents: everything between the readers and the user interface is real.</summary>
public sealed class TrackerEngineTests : IDisposable
{
    readonly TestFolder _dir = new();
    readonly TestMonitor _monitor = new();
    readonly TestReader _git = new();
    public void Dispose() => _dir.Dispose();

    sealed class TestMonitor : IChangeMonitor
    {
        public event Action<RepoChange>? RepoChanged;
        public event Action<AgentChange>? AgentChanged;
        public IReadOnlyList<VolumeStatus> Status => [];
        public MonitorTargets? Targets;
        public int Saved;
        public Task SetTargetsAsync(MonitorTargets t, CancellationToken ct) { Targets = t; return Task.CompletedTask; }
        public void SavePositions() => Saved++;
        public void Tell(string repo) => RepoChanged?.Invoke(new(repo, RefreshScope.Everything));
        public void TellAgent(string agent) => AgentChanged?.Invoke(new(agent, false, [], []));
        public ValueTask DisposeAsync() => default;
    }

    /// <summary>The demo repositories, with a switch for one more worktree.</summary>
    sealed class TestReader : IRepoReader
    {
        public readonly DemoRepoReader Inner = new();
        public int Reads;
        public Task<RepoSnapshot> ReadAsync(RepoConfig r, RepoSnapshot? p, RefreshScope s, IMergeCache m, CancellationToken ct) { Interlocked.Increment(ref Reads); return Inner.ReadAsync(r, p, s, m, ct); }
        public Task<RepoIdentity> IdentifyAsync(string path, CancellationToken ct) => Task.FromResult(new RepoIdentity(RepoState.Ok, path, path + "/.git", null, null, [], null));
        public Task<RepoSnapshot> ResolveMergesAsync(RepoConfig r, RepoSnapshot s, IMergeCache m, CancellationToken ct) => Inner.ResolveMergesAsync(r, s, m, ct);
        public Task<IReadOnlyList<CommitInfo>> ReadCommitsAsync(RepoSnapshot s, string tip, int max, CancellationToken ct) => Inner.ReadCommitsAsync(s, tip, max, ct);
        public Task<IReadOnlyList<CommitInfo>> ReadOpenCommitsAsync(RepoSnapshot s, CancellationToken ct) => Inner.ReadOpenCommitsAsync(s, ct);
        public Task<IReadOnlyList<string>> FindRepositoriesAsync(string f, int d, CancellationToken ct) => Inner.FindRepositoriesAsync(f, d, ct);
        public Task<IReadOnlyList<string>> FindTrackedNoiseAsync(string p, IReadOnlyList<string> n, CancellationToken ct) => Inner.FindTrackedNoiseAsync(p, n, ct);
        public IReadOnlyList<OrphanFolder> FindOrphans(IEnumerable<(string Root, string? Agent)> r, CancellationToken ct) => Inner.FindOrphans(r, ct);
    }

    TrackerEngine Create()
    {
        var settings = new SettingsStore(_dir["settings.json"]);
        if (settings.Current.Repos.Count == 0) settings.Update(_ => DemoData.Settings);
        return new(settings, new IndexStore(_dir["index.db"]), _git, _monitor, new Attributor(), DemoData.Sources, EngineHarness.Quick, EngineHarness.Home(_dir));
    }

    static async Task Until(Func<bool> done, string what)
    {
        for (int i = 0; i < 300; i++) { if (done()) return; await Task.Delay(50, TestContext.Current.CancellationToken); }
        Assert.Fail("Timeout: " + what);
    }

    static async Task ReadyAsync(TrackerEngine e)
    {
        e.Start();
        await Until(() => e.Repos.All(r => r.Snapshot.State == RepoState.Ok) && e.Agents.All(a => a.Totals is { Conversations: > 0 } && !a.Syncing), "first read");
        await Until(() => e.GetRepo("demo-shop")!.For("branch:claude/checkout-retry").Creator is { ConversationTitle: not null }, "attribution");
    }

    [Fact]
    public async Task First_run_shows_everything_and_raises_no_pop_up()
    {
        await using var e = Create();
        int notices = 0; e.NoticeRaised += _ => notices++;
        await ReadyAsync(e);
        await Until(() => e.Todo.Any(t => t.Urgency == Urgency.AtRisk) && _monitor.Targets?.Repos.Count == 6, "to-do list");
        var creator = e.GetRepo("demo-shop")!.For("branch:claude/checkout-retry").Creator!;
        Assert.Equal(ClaimLevel.Certain, creator.Level);
        Assert.Equal("Retry failed payments at checkout", creator.ConversationTitle);
        Assert.Contains(e.Todo, t => t.Title.Contains("cart-drawer") && t.Urgency == Urgency.AtRisk);
        await Until(() => e.GetConversationCounts("demo-shop").ContainsKey(AgentIds.Codex), "chats of the repository");
        await Task.Delay(1500, TestContext.Current.CancellationToken);
        Assert.Equal(0, notices);
        Assert.Empty(e.Index.GetActivity(null, 10));
    }

    [Fact]
    public async Task A_new_worktree_gives_one_pop_up_with_the_agent()
    {
        await using var e = Create();
        var notices = new List<Notice>(); e.NoticeRaised += n => { lock (notices) notices.Add(n); };
        await ReadyAsync(e);
        _git.Inner.Extra = true;
        _monitor.Tell("demo-mobile");
        await Until(() => { lock (notices) return notices.Count > 0; }, "pop-up");
        await Task.Delay(500, TestContext.Current.CancellationToken);
        var n = Assert.Single(notices);
        Assert.Equal(("New worktree in Acme.Mobile", AgentIds.Codex), (n.Title, n.Agent));
        Assert.Contains("codex/widget-refresh", n.Text);
        Assert.NotEmpty(e.Index.GetActivity("demo-mobile", 10));
    }

    [Fact]
    public async Task Changes_while_the_app_was_closed_are_reported_together()
    {
        await using (var e = Create()) await ReadyAsync(e);
        Assert.True(_monitor.Saved > 0);
        _git.Inner.Extra = true;
        await using var again = Create();
        Assert.Equal(RepoState.Ok, again.GetRepo("demo-shop")!.Snapshot.State);
        Notice? got = null; again.NoticeRaised += n => got = n;
        again.Start();
        await Until(() => got is not null, "pop-up");
        Assert.Equal(("Changes while AgentRepos was closed", "activity"), (got!.Title, got.Route));
    }

    [Fact]
    public async Task A_restart_without_changes_shows_the_same_and_reports_nothing()
    {
        IReadOnlyList<RepoSnapshot> before;
        await using (var e = Create()) { await ReadyAsync(e); await Until(() => e.ScansRunning == 0 && e.Repos.All(r => r.Snapshot.Branches.All(b => b.Merge != MergeState.Checking)), "merge tests"); before = [.. e.Repos.Select(r => r.Snapshot)]; }
        Assert.Contains(before, s => s.Worktrees.Any(w => !w.Exists));
        await using var again = Create();
        // Properties that are true by default must come back as false
        Assert.Equal(before.SelectMany(s => s.Worktrees).Select(w => (w.Path, w.Exists, w.Dirty, w.CreatedAt)), again.Repos.SelectMany(r => r.Snapshot.Worktrees).Select(w => (w.Path, w.Exists, w.Dirty, w.CreatedAt)));
        Assert.Equal(before.SelectMany(s => s.Branches).Select(b => (b.Name, b.Merge, b.Unpushed)), again.Repos.SelectMany(r => r.Snapshot.Branches).Select(b => (b.Name, b.Merge, b.Unpushed)));
        int reads = _git.Reads;
        again.Start();
        await Until(() => _git.Reads >= reads + again.Repos.Count && again.ScansRunning == 0, "second scan");
        await Task.Delay(500, TestContext.Current.CancellationToken);
        Assert.Empty(again.Index.GetActivity(null, 10));
    }

    [Fact]
    public async Task Pop_ups_follow_the_settings()
    {
        await using var e = Create();
        e.Settings.Update(s => s with { Notifications = s.Notifications with { Enabled = false } });
        int notices = 0; e.NoticeRaised += _ => notices++;
        await ReadyAsync(e);
        _git.Inner.Extra = true;
        _monitor.Tell("demo-mobile");
        await Until(() => e.Index.GetActivity("demo-mobile", 10).Count > 0, "activity");
        await Task.Delay(1500, TestContext.Current.CancellationToken);
        Assert.Equal(0, notices);
    }

    [Fact]
    public async Task Marks_and_settings_change_the_published_state()
    {
        await using var e = Create();
        await ReadyAsync(e);
        await Until(() => e.Todo.Count > 0, "to-do list");
        var item = e.Todo.First(t => t.State == TodoState.Open);
        e.MarkTodo(item, TodoState.Done);
        Assert.Equal(TodoState.Done, e.Todo.Single(t => t.Key == item.Key).State);
        e.MarkTodo(item, TodoState.Open);
        Assert.Equal(TodoState.Open, e.Todo.Single(t => t.Key == item.Key).State);

        e.UpdateRepo("demo-shop", r => r with { Monitored = false });
        await Until(() => e.Todo.All(t => t.RepoId != "demo-shop") && _monitor.Targets!.Repos.All(r => r.RepoId != "demo-shop"), "monitor off");
        Assert.DoesNotContain(e.Repos, r => r.Config.Id == "demo-shop");
        e.UpdateRepo("demo-shop", r => r with { Monitored = true });
        await Until(() => e.Todo.Any(t => t.RepoId == "demo-shop"), "monitor on");
        e.RemoveRepo("demo-shop");
        await Until(() => e.GetRepo("demo-shop") is null && e.Todo.All(t => t.RepoId != "demo-shop"), "removed");

        Assert.Equal((1, 1), (await e.AddReposAsync([@"D:\Code\Acme.Api\", @"D:\Code\new-one"], TestContext.Current.CancellationToken)) is var a ? (a.Added, a.Known) : default);
        e.Settings.Update(s => s with { Agents = s.Agents.SetItem(AgentIds.Cursor, false) });
        Assert.DoesNotContain(AgentIds.Cursor, e.TrackedAgents);
        Assert.False(e.Agents.Single(x => x.Agent == AgentIds.Cursor).Tracked);
    }

    [Fact]
    public async Task A_repository_that_was_added_while_the_file_was_locked_is_still_there_after_the_end_of_the_app()
    {
        await using (var e = Create())
        {
            using (new FileStream(_dir["settings.json"], FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                Assert.Equal(1, (await e.AddReposAsync([@"D:\Code\new-one"], TestContext.Current.CancellationToken)).Added);
            Assert.NotNull(e.Settings.SaveProblem);
        }
        Assert.Contains(new SettingsStore(_dir["settings.json"]).Current.Repos, r => r.Path == @"D:\Code\new-one");
    }

    [Fact]
    public async Task Details_join_the_branch_and_its_worktree()
    {
        await using var e = Create();
        await ReadyAsync(e);
        var d = await e.GetDetailsAsync("demo-shop", "worktree:checkout-retry", TestContext.Current.CancellationToken);
        Assert.Equal("claude/checkout-retry", d!.Branch!.Name);
        Assert.Equal(3, d.Commits.Count);
        Assert.All(d.Commits, c => Assert.Equal(AgentIds.Claude, d.CommitAgents[c.Oid]));
        Assert.All(d.Worktree!.Work!.Files, f => Assert.Equal(AgentIds.Claude, d.FileAgents[f.Path]));
        Assert.Equal("Retry failed payments at checkout", Assert.Single(d.Conversations).Row.Title);
        Assert.Null(await e.GetDetailsAsync("demo-shop", "branch:none", TestContext.Current.CancellationToken));
    }
}
