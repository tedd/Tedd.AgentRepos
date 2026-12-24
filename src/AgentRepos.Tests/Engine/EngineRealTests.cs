using System.Collections.Concurrent;
using AgentRepos.Core.Engine;
using AgentRepos.Core.Git;
using AgentRepos.Core.Model;
using AgentRepos.Core.Monitoring;
using AgentRepos.Core.Storage;
using AgentRepos.Core.Tracking;
using AgentRepos.Tests.Git;
using static AgentRepos.Tests.Engine.EngineHarness;

namespace AgentRepos.Tests.Engine;

/// <summary>The engine with the real git and the real change monitor, on scratch repositories.</summary>
public sealed class EngineRealTests : IDisposable
{
    readonly TestFolder _dir = new();
    readonly ConcurrentQueue<Notice> _notices = [];
    int _statusRuns;
    public void Dispose() => _dir.Dispose();

    TrackerEngine Create(IReadOnlyList<RepoConfig> repos)
    {
        var settings = new SettingsStore(_dir["data/settings.json"]);
        if (settings.Current.Repos.Count == 0) settings.Update(s => s with { Repos = [.. repos] });
        var index = new IndexStore(_dir["data/index.db"]);
        var reader = GitRepo.Reader(_dir, out var git, ("GIT_CONFIG_GLOBAL", _dir.Write("reader.gitconfig", "")));
        git.Started = a => { if (a[0] == "status") Interlocked.Increment(ref _statusRuns); };
        var e = new TrackerEngine(settings, index, reader, new ChangeMonitor(index), new Attributor(), [], Quick with { Notice = TimeSpan.FromSeconds(1), CatchUp = TimeSpan.FromSeconds(6) }, Home(_dir));
        e.NoticeRaised += _notices.Enqueue;
        return e;
    }

    [Fact]
    public async Task A_restart_tells_all_changes_of_the_closed_time_in_one_summary()
    {
        var repos = new List<GitRepo>();
        for (int i = 0; i < 3; i++)
        {
            var r = new GitRepo(_dir, "repo" + i);
            r.Commit("a", ("a.txt", "a"));
            r.Run("worktree", "add", "-q", "-b", "agent/w" + i, _dir["wt" + i]);
            repos.Add(r);
        }
        RepoConfig[] list = [.. repos.Select((r, i) => new RepoConfig { Id = "r" + i, Path = r.Path })];
        await using (var e = Create(list))
        {
            e.Start();
            await Until(() => e.Coverage.Complete && e.ScansRunning == 0, "first run");
            // The position is saved when the monitor has read the journal up to now.
            await Until(() => { e.SaveNow(); return e.Index.GetValue("journal:" + Path.GetPathRoot(_dir.Path)) is not null || e.MonitorStatus.Any(s => s.Method != "Change journal"); }, "position");
            await QuietAsync(3000);
        }
        for (int i = 0; i < 3; i++)
        {
            repos[i].Run("branch", "agent/new" + i);
            repos[i].Write("new.txt", "work of an agent", _dir["wt" + i]);
        }
        await QuietAsync(1100); // the times of files and of the start are compared
        await using var again = Create(list);
        again.Start();
        await Until(() => !_notices.IsEmpty, "summary");
        await Until(() => again.Coverage.Complete, "end of the start");
        await QuietAsync(2500);
        Assert.Equal("Changes while AgentRepos was closed: 6 changes in 3 repositories.", string.Join(" | ", _notices.Select(n => n.Title + ": " + n.Text)));
        repos[0].Run("branch", "agent/live");
        await Until(() => _notices.Count == 2, "pop-up");
        Assert.Equal("New branch in repo0", _notices.Last().Title);
    }

    [Fact]
    public async Task Uncommitted_work_is_shown_again_when_a_moved_folder_is_back()
    {
        var r = new GitRepo(_dir);
        r.Commit("a", ("a.txt", "a"));
        r.Run("worktree", "add", "-q", "-b", "agent/x", _dir["wt"]);
        r.Write("new.txt", "work of an agent", _dir["wt"]);
        await using var e = Create([r.Config()]);
        e.Start();
        WorktreeInfo? Tree() => e.GetRepo("r1")!.Snapshot.Worktrees.FirstOrDefault(w => w.Id == "wt");
        await Until(() => Tree()?.Dirty == true, "first scan");
        await Until(() => { try { Directory.Move(_dir["wt"], _dir["away"]); return true; } catch (IOException) { return false; } }, "move");
        r.Commit("b", ("b.txt", "b"));
        e.Refresh("r1");
        await Until(() => Tree() is { Exists: false }, "missing folder");
        await Until(() => { try { Directory.Move(_dir["away"], _dir["wt"]); return true; } catch (IOException) { return false; } }, "move back");
        await Until(() => Tree() is { Exists: true, Dirty: true }, "uncommitted work");
    }

    static WorktreeInfo Tree(TrackerEngine e, string id = "wt") => e.GetRepo("r1")!.Snapshot.Worktrees.Single(w => w.Id == id);

    /// <summary>The first scans are done, the monitor watches, and no change waits.</summary>
    async Task WatchingRealAsync(TrackerEngine e)
    {
        await Until(() => e.Coverage.Complete && e.MonitorStatus.Count > 0, "first scans");
        int runs = -1;
        for (int i = 0; runs != _statusRuns || e.ScansRunning > 0; i++) { Assert.True(i < 30, "The status is read all the time"); runs = _statusRuns; await QuietAsync(2500); }
    }

    /// <summary>Names of build folders alone say nothing: an agent can have its work there.</summary>
    [Theory]
    [InlineData("a script that only the branch of the agent has")] [InlineData("a script that is committed later")] [InlineData("a script that is committed while the app is closed")]
    [InlineData("a script in an ignored folder")] [InlineData("a folder that is older than its first file")]
    public async Task Work_in_a_build_folder_is_seen(string what)
    {
        var r = new GitRepo(_dir);
        r.Commit("a", ("a.txt", "a"), (".gitignore", what.Contains("ignored") ? "bin/\n" : "obj/\n"));
        r.Run("worktree", "add", "-q", "-b", "agent/x", _dir["wt"]);
        void AddScript() { r.Write("tools/bin/run.cmd", "one", _dir["wt"]); r.RunIn(_dir["wt"], "add", "-f", "tools/bin/run.cmd"); r.RunIn(_dir["wt"], "commit", "-q", "-m", "script"); }
        if (what.Contains("only the branch") || what.Contains("ignored")) AddScript();
        if (what.Contains("closed"))
        {
            await using (var first = Create([r.Config()])) { first.Start(); await WatchingRealAsync(first); }
            AddScript();
        }
        await using var e = Create([r.Config()]);
        e.Start();
        await WatchingRealAsync(e);
        if (what.Contains("later")) AddScript();
        if (what.Contains("older")) Directory.CreateDirectory(_dir["wt/tools/bin"]);
        await WatchingRealAsync(e);
        Assert.True(Tree(e).KnownClean);
        r.Write("tools/bin/run.cmd", "work of an agent", _dir["wt"]);
        await Until(() => Tree(e).Dirty, "uncommitted work");
        await Until(() => e.Todo.Any(t => t.Files == 1), "item in the list");
    }

    [Fact]
    public async Task A_build_starts_no_git_process()
    {
        var r = new GitRepo(_dir);
        r.Commit("a", ("a.txt", "a"), (".gitignore", "[Bb]in/\n[Oo]bj/\n/artifacts/\nnode_modules/*\n"));
        r.Run("worktree", "add", "-q", "-b", "agent/x", _dir["wt"]);
        await using var e = Create([r.Config()]);
        e.Start();
        await WatchingRealAsync(e);
        void Build(int n) { foreach (var f in (string[])["src/bin/Debug/x.dll", "src/obj/x.json", "artifacts/bin/x/x.dll", "node_modules/p/x.js"]) for (int i = 0; i < 20; i++) r.Write(f + i, "build " + n, _dir["wt"]); }
        int runs = _statusRuns;
        Build(1);
        await Until(() => Tree(e).Work!.IgnoredFolders.Count == 4, "status with the new folders");
        await WatchingRealAsync(e);
        Assert.InRange(_statusRuns - runs, 1, 6); // git must say once that it ignores the folders. A slow computer reports the files in some parts.
        runs = _statusRuns;
        for (int n = 2; n < 6; n++) { Build(n); await QuietAsync(1200); }
        await QuietAsync(2500);
        Assert.Equal((runs, true), (_statusRuns, Tree(e).KnownClean));
        r.Write("src/new.txt", "work", _dir["wt"]);
        await Until(() => Tree(e).Dirty, "uncommitted work");
    }

    /// <summary>The list of the files can be too long there, but it is known: one pop-up, a complete coverage, and no more reads.</summary>
    [Theory] [InlineData("b.txt")] [InlineData("b.ipynb")]
    public async Task Work_in_a_repository_with_an_own_filter_program_is_told_once(string file)
    {
        var r = new GitRepo(_dir);
        r.Commit("a", (".gitattributes", "*.ipynb filter=strip\n"), ("b.txt", "a"), ("b.ipynb", "a"));
        r.Run("config", "filter.strip.clean", "cat");
        r.Run("worktree", "add", "-q", "-b", "agent/x", _dir["wt"]);
        await using var e = Create([r.Config()]);
        e.Start();
        await WatchingRealAsync(e);
        Assert.True(e.Coverage.Complete);
        r.Write(file, "work of an agent", _dir["wt"]);
        await Until(() => !_notices.IsEmpty, "pop-up");
        await WatchingRealAsync(e);
        Assert.Equal(["Uncommitted changes in repo"], _notices.Select(n => n.Title));
        Assert.Equal([ActivityKind.WorktreeDirty], e.Index.GetActivity("r1", 10).Select(a => a.Kind));
        Assert.Equal((true, 1, file == "b.ipynb"), (e.Coverage.Complete, Tree(e).Work!.Total, e.Todo.Single(t => t.Files > 0).Why.Contains("without a change")));
        int runs = _statusRuns;
        await QuietAsync(3000);
        Assert.Equal(runs, _statusRuns);
    }

    /// <summary>The commands of the dialog run as the user pastes them. Commits that came after the last read must stay.</summary>
    [Theory] [InlineData("not monitored")] [InlineData("not readable")]
    public async Task The_commands_for_an_old_state_destroy_no_commit(string why)
    {
        var r = new GitRepo(_dir);
        r.Commit("a", ("a.txt", "a"));
        r.Run("worktree", "add", "-q", "-b", "agent/x", _dir["wt"]);
        r.CommitIn(_dir["wt"], "part 1", ("b.txt", "b")); r.CommitIn(_dir["wt"], "part 2", ("c.txt", "c"));
        r.Run("merge", "-q", "--squash", "agent/x"); r.Commit("squash");
        r.Run("worktree", "add", "-q", "--detach", _dir["det"]);
        await using var e = Create([r.Config()]);
        e.Start();
        await WatchingRealAsync(e);
        Assert.Equal((MergeState.MergedBySquash, true, true), (e.GetRepo("r1")!.Snapshot.Branches.Single(b => b.Name == "agent/x").Merge, Tree(e).KnownClean, Tree(e, "det").KnownClean));
        async Task<List<CopyCommand>> Commands()
        {
            var l = new List<CopyCommand>();
            foreach (var key in (string[])[ItemKeys.Branch("agent/x"), ItemKeys.Worktree("det")]) l.AddRange(GitCommands.For((await e.GetDetailsAsync("r1", key, TestContext.Current.CancellationToken))!));
            return l;
        }
        Assert.Equal(["Remove the worktree", "Delete the branch", "Remove the worktree"], (await Commands()).Select(c => c.Label));

        if (why == "not monitored") e.Settings.Update(s => s with { Repos = [r.Config() with { Monitored = false }] });
        else { _dir.Write("reader.gitconfig", "[broken"); e.Refresh("r1"); await Until(() => e.GetRepo("r1")!.Snapshot.State == RepoState.Error, "failed read"); }
        string[] lost = [r.CommitIn(_dir["wt"], "part 3", ("d.txt", "d")), r.CommitIn(_dir["det"], "no branch", ("e.txt", "e"))];
        foreach (var c in (await Commands()).Where(c => c.Text is not null))
            try { r.Run([.. System.Text.RegularExpressions.Regex.Matches(c.Text![4..], "'[^']*'|[^ ]+").Select(m => m.Value.Trim('\''))]); } catch (InvalidOperationException) { }
        Assert.Equal(lost[0], r.Run("rev-parse", "agent/x"));
        Assert.Equal(lost[1], r.RunIn(_dir["det"], "rev-parse", "HEAD"));
    }
}
