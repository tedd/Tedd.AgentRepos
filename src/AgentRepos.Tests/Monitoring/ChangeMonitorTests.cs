using AgentRepos.Core.Monitoring;

namespace AgentRepos.Tests.Monitoring;

// Inside of the namespace, because "Git" is also a namespace of the tests.
using static AgentRepos.Tests.Monitoring.MonitorHarness;

/// <summary>Real repositories on the volume of the test folder. "watcher: true" forces the FileSystemWatcher.</summary>
public sealed class ChangeMonitorTests : IDisposable
{
    readonly TestFolder _dir = new();
    public void Dispose() => _dir.Dispose();

    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task Git_commands_give_the_smallest_scope(bool watcher)
    {
        await using var m = new MonitorHarness(_dir, watcher);
        var app = m.NewRepo(); var a = m.AddWorktree("a"); m.AddWorktree("b");
        await m.StartAsync();
        Assert.Equal([watcher ? "File watcher" : "Change journal"], m.Monitor.Status.Select(s => s.Method));

        Git(app, "branch", "feature/x");
        Assert.Equal("Refs", await m.TakeRepoAsync());
        Git(app, "tag", "v1");
        Assert.Equal("Refs", await m.TakeRepoAsync());
        Git(app, "branch", "-D", "feature/x");
        Assert.Equal("Refs", await m.TakeRepoAsync());

        _dir.Write("wt/a/deep/new.txt", "x");
        Assert.Equal("Status[a]", await m.TakeRepoAsync());
        Git(a, "add", ".");
        Assert.Equal("Status[a]", await m.TakeRepoAsync());
        Git(a, "commit", "-qm", "work");
        Assert.Equal("Refs, Status[a]", await m.TakeRepoAsync());
        _dir.Write("app/a.txt", "two");
        Assert.Equal("Status[main]", await m.TakeRepoAsync());

        Git(app, "pack-refs", "--all");
        Assert.Equal("Refs", await m.TakeRepoAsync());
        Git(a, "checkout", "-q", "--detach");
        Assert.Equal("Refs, Worktrees, Status[a]", await m.TakeRepoAsync());
        Git(app, "worktree", "lock", a);
        Assert.Equal("Worktrees", await m.TakeRepoAsync());
        Git(app, "config", "branch.main.remote", "origin");
        Assert.Equal("Refs", await m.TakeRepoAsync());
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task Stash_commands_report_stashes(bool watcher)
    {
        await using var m = new MonitorHarness(_dir, watcher);
        var app = m.NewRepo();
        await m.StartAsync();
        for (int i = 0; i < 3; i++)
        {
            _dir.Write("app/a.txt", "change " + i);
            await m.TakeAsync();
            Git(app, "stash", "push", "-q");
            Assert.Contains("Stashes", await m.TakeRepoAsync());
        }
        // Changes only the log of the stash.
        Git(app, "stash", "drop", "-q", "stash@{1}");
        Assert.Contains("Stashes", await m.TakeRepoAsync());
        Git(app, "stash", "clear");
        Assert.Contains("Stashes", await m.TakeRepoAsync());
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task Work_in_a_submodule_is_a_change_of_its_worktree(bool watcher)
    {
        await using var m = new MonitorHarness(_dir, watcher);
        var app = m.NewRepo(); var server = m.NewRepo("lib"); m.Repos.RemoveAt(1);
        Git(app, "-c", "protocol.file.allow=always", "submodule", "--quiet", "add", server, "ext/lib"); Git(app, "commit", "-qm", "add lib");
        var a = m.AddWorktree("a"); Git(a, "-c", "protocol.file.allow=always", "submodule", "--quiet", "update", "--init");
        await m.StartAsync();
        foreach (var (lib, scope) in (KeyValuePair<string, string>[])[new(_dir["app/ext/lib"], "Status[main]"), new(_dir["wt/a/ext/lib"], "Status[a]")])
        {
            Git(lib, "commit", "-q", "--allow-empty", "-m", "own");
            Assert.Equal(scope, await m.TakeRepoAsync());
            Git(lib, "push", "-q", "origin", "HEAD:refs/heads/" + Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(lib)))); // writes only refs/remotes
            Assert.Equal(scope, await m.TakeRepoAsync());
            Git(lib, "hash-object", "-w", _dir["app/a.txt"]);
            Assert.Equal("", await m.TakeRepoAsync());
        }
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task Things_that_do_not_matter_are_not_reported(bool watcher)
    {
        await using var m = new MonitorHarness(_dir, watcher);
        var app = m.NewRepo("app", false, "src/bin", "node_modules"); m.AddWorktree("a");
        m.Repos[0] = m.Repos[0] with { Ignored = [.. m.Repos[0].Ignored, ("a", "obj")] };
        foreach (var f in (string[])["app/src/bin/", "app/node_modules/p/", "wt/a/obj/"]) Directory.CreateDirectory(_dir[f]);
        await m.StartAsync();

        // private refs of agents
        for (int i = 0; i < 5; i++) Git(app, "update-ref", $"refs/codex/turn-diffs/checkpoints/{i}/x", "HEAD");
        Git(app, "update-ref", "-d", "refs/codex/turn-diffs/checkpoints/1/x");
        Assert.Equal("", await m.TakeRepoAsync());
        // objects
        _dir.Write("outside.txt", "content");
        Git(app, "hash-object", "-w", _dir["outside.txt"]);
        Assert.Equal("", await m.TakeRepoAsync());
        // lock files alone
        foreach (var l in (string[])["app/.git/index.lock", "app/.git/HEAD.lock", "app/.git/worktrees/a/index.lock"]) { _dir.Write(l, ""); File.Delete(_dir[l]); }
        _dir.Write("app/.git/COMMIT_EDITMSG", "x"); _dir.Write("app/.git/logs/HEAD", "x");
        Assert.Equal("", await m.TakeRepoAsync());
        // build output
        for (int i = 0; i < 50; i++) { _dir.Write($"app/src/bin/debug/{i}/x.dll", "x"); _dir.Write($"app/node_modules/p/{i}/index.js", "x"); _dir.Write($"wt/a/obj/{i}", "x"); }
        Directory.Move(_dir["app/node_modules/p"], _dir["app/node_modules/q"]);
        Directory.Delete(_dir["app/node_modules/q"], true);
        Assert.Equal("", await m.TakeRepoAsync());
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task A_build_folder_counts_when_git_does_not_ignore_it(bool watcher)
    {
        await using var m = new MonitorHarness(_dir, watcher);
        m.NewRepo(); m.NewRepo("other", false, "tools/bin");
        Directory.CreateDirectory(_dir["app/tools/bin"]); Directory.CreateDirectory(_dir["other/tools/bin"]);
        await m.StartAsync();
        _dir.Write("app/tools/bin/run.cmd", "x"); _dir.Write("other/tools/bin/run.cmd", "x");
        var (repos, _) = await m.TakeAsync();
        Assert.Equal("Status[main]", repos["app"]);
        Assert.False(repos.ContainsKey("other"));
        // From now on git shows the folder. The change above was dropped.
        m.Repos[1] = m.Repos[1] with { Ignored = [] };
        await m.SetAsync();
        Assert.Equal("Status[main]", await m.TakeRepoAsync("other"));
        m.Repos[1] = m.Repos[1] with { Ignored = [("", "tools/bin")] };
        await m.SetAsync();
        Assert.Equal("", await m.TakeRepoAsync("other"));
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task Worktrees_that_appear_and_disappear(bool watcher)
    {
        await using var m = new MonitorHarness(_dir, watcher);
        var app = m.NewRepo();
        await m.StartAsync();

        var a = m.AddWorktree("a");
        var scope = await m.TakeRepoAsync();
        Assert.Contains("Refs, Worktrees", scope);
        // The app hears of the worktree, reads it, and sets the targets. A file from before that call must not be lost.
        _dir.Write("wt/a/early.txt", "x");
        await m.SetAsync();
        Assert.Contains("Status[a]", await m.TakeRepoAsync());
        _dir.Write("wt/a/late.txt", "x");
        Assert.Equal("Status[a]", await m.TakeRepoAsync());

        Git(app, "worktree", "remove", "--force", a);
        Assert.Contains("Worktrees", await m.TakeRepoAsync());

        // Deleted by hand: git writes nothing in this case.
        var b = m.AddWorktree("b");
        await m.SetAsync(); await m.TakeAsync();
        Directory.Delete(b, true);
        Assert.Contains("Worktrees", await m.TakeRepoAsync());
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task A_worktree_folder_can_be_renamed_and_comes_back(bool watcher)
    {
        await using var m = new MonitorHarness(_dir, watcher);
        m.NewRepo(); var a = m.AddWorktree("a");
        await m.StartAsync();
        Directory.Move(a, a + "2");
        if (watcher) await Until(() => !m.Monitor.IsIdle, "The missing folder was not found");
        Assert.Equal("Worktrees", await m.TakeRepoAsync());
        _dir.Write("wt/a2/x.txt", "not a worktree now");
        Assert.Equal("", await m.TakeRepoAsync());
        Directory.Move(a + "2", a);
        if (watcher) await Until(() => !m.Monitor.IsIdle, "The folder that came back was not found");
        Assert.Equal("Worktrees, Status[a]", await m.TakeRepoAsync());
        _dir.Write("wt/a/x.txt", "changed");
        Assert.Equal("Status[a]", await m.TakeRepoAsync());
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task Reftable_repositories(bool watcher)
    {
        await using var m = new MonitorHarness(_dir, watcher);
        var app = m.NewRepo("app", true); var a = m.AddWorktree("a");
        await m.StartAsync();
        Git(app, "branch", "x");
        Assert.Equal("Refs, Worktrees, Stashes", await m.TakeRepoAsync());
        Git(a, "checkout", "-q", "--detach");
        Assert.Contains("Status[a]", await m.TakeRepoAsync());
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task Agent_folders(bool watcher)
    {
        await using var m = new MonitorHarness(_dir, watcher);
        _dir.Write("agent/top.json", "1"); _dir.Write("agent/sub/x.json", "1"); _dir.Write("agent/sessions/2026/one.jsonl", "1");
        m.Agents.Add(new("x", [new(_dir["agent"].Replace('\\', '/'), false), new(_dir["agent/sessions"], true), new(_dir["not/there/yet"], true)], []));
        m.Agents.Add(new("y", [new(_dir["agent/sessions"], true)], []));
        await m.StartAsync();
        async Task<string> Folders(string id) => (await m.TakeAsync()).Agents.TryGetValue(id, out var d) ? string.Join(',', d.Folders.Select(f => Path.GetRelativePath(_dir.Path, f).Replace('\\', '/')).Order()) : "";

        File.AppendAllText(_dir["agent/sessions/2026/one.jsonl"], "2");
        var (_, both) = await m.TakeAsync();
        foreach (var id in (string[])["x", "y"])
        {
            Assert.Contains(_dir["agent/sessions/2026"], both[id].Folders);
            // The file watcher can also tell that the folder itself changed, and then reports its parent.
            if (!watcher) Assert.Single(both[id].Folders);
        }
        Assert.False(both["x"].Full);

        if (!watcher) // as above: the watcher also tells that "agent/sub" itself changed
        {
            _dir.Write("agent/sub/y.json", "1");
            Assert.Equal("", await Folders("x"));
        }
        // replaced by rename, as agents do
        _dir.Write("agent/top.json.tmp", "2"); File.Move(_dir["agent/top.json.tmp"], _dir["agent/top.json"], true);
        Assert.Equal("agent", await Folders("x"));
        _dir.Write("agent/top.json", "written in place");
        Assert.Equal("agent", await Folders("x"));

        if (watcher) return; // there it takes until the next check of the folders
        _dir.Write("not/there/yet/deep/file", "1");
        Assert.Contains("not/there/yet/deep", await Folders("x"));
    }

    [Fact]
    public async Task Polled_files_are_reported_by_file()
    {
        _dir.Write("agent/state.db", "x");
        using var wal = new FileStream(_dir["agent/state.db-wal"], FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete, 1);
        wal.Write(new byte[5000]);
        await using var m = new MonitorHarness(_dir);
        m.Agents.Add(new("x", [], [_dir["agent/state.db"]]));
        await m.SetAsync();
        await Until(() => !m.Monitor.IsIdle, "The new file was not reported");
        Assert.Equal([_dir["agent/state.db"]], (await m.TakeAsync()).Agents["x"].Files);
        wal.Position = 0; wal.Write(new byte[10]);
        await Until(() => !m.Monitor.IsIdle, "The write was not seen");
        var x = (await m.TakeAsync()).Agents["x"];
        Assert.Equal([_dir["agent/state.db"]], x.Files);
        Assert.Empty(x.Folders);
        Assert.False(x.Full);
    }

    [Fact]
    public async Task Reading_a_database_does_not_report_a_change()
    {
        // A database whose owner stopped without cleaning up: a copy of all three files while it is open.
        Directory.CreateDirectory(_dir["agent"]);
        using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_dir["src.db"]};Pooling=False"))
        {
            db.Open();
            foreach (var sql in (string[])["pragma journal_mode=wal", "create table t(a)", "insert into t values(randomblob(9000))"]) { using var c = db.CreateCommand(); c.CommandText = sql; c.ExecuteNonQuery(); }
            foreach (var side in (string[])["", "-wal", "-shm"])
            {
                using var from = new FileStream(_dir["src.db" + side], FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var to = File.Create(_dir["agent/state.db" + side]);
                from.CopyTo(to);
            }
        }
        await using var m = new MonitorHarness(_dir);
        m.Agents.Add(new("x", [new(_dir["agent"], true)], []));
        await m.StartAsync();
        var before = File.GetLastWriteTimeUtc(_dir["agent/state.db-shm"]);
        for (int i = 0; i < 2; i++)
        {
            using (var db = Core.Agents.ForeignDb.Open(_dir["agent/state.db"], shared: true)) using (var c = db.CreateCommand()) { c.CommandText = "select count(*) from t"; Assert.Equal(1L, c.ExecuteScalar()); }
            Assert.Empty((await m.TakeAsync()).Agents);
        }
        Assert.NotEqual(before, File.GetLastWriteTimeUtc(_dir["agent/state.db-shm"])); // the trap is real: the read did write
        using (var f = new FileStream(_dir["agent/state.db"], FileMode.Open, FileAccess.Write, FileShare.ReadWrite)) f.Write(new byte[1]);
        Assert.Equal([_dir["agent"]], (await m.TakeAsync()).Agents["x"].Folders);
    }

    [Fact]
    public async Task Never_blocks_deleting_or_renaming_a_watched_folder()
    {
        await using var m = new MonitorHarness(_dir);
        m.NewRepo(); var a = m.AddWorktree("a"); m.AddWorktree("b");
        m.Agents.Add(new("x", [new(_dir["agents/home"], true)], []));
        _dir.Write("agents/home/s/1", "1");
        await m.StartAsync();
        for (int i = 0; i < 20; i++) { _dir.Write($"wt/a/d{i}/e/f.txt", "x"); _dir.Write($"agents/home/s{i}/f", "x"); }
        await m.TakeAsync(); // now the reader has opened all these folders once

        // A parent can only be renamed when no handle is open anywhere below it.
        Directory.Move(_dir["wt"], _dir["moved"]);
        Assert.Contains("Worktrees", await m.TakeRepoAsync());
        Directory.Move(_dir["moved"], _dir["wt"]);
        await m.TakeAsync();
        Directory.Move(_dir["agents"], _dir["agents2"]);
        Directory.Delete(_dir["agents2"], true);
        Directory.Move(a, a + "x");
        Directory.Delete(a + "x", true);
        Assert.False(Directory.Exists(a + "x"));
        Directory.Move(_dir["app"], _dir["app2"]);
        Assert.Equal("All", await m.TakeRepoAsync());
    }

    [Fact]
    public async Task Junctions_are_resolved()
    {
        await using var m = new MonitorHarness(_dir);
        m.NewRepo("real");
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", _dir["link"], _dir["real"]]) { CreateNoWindow = true, RedirectStandardOutput = true })!.WaitForExit();
        Assert.True(Directory.Exists(_dir["link/.git"]));
        m.Repos.RemoveAll(r => r.RepoId == "real");
        m.Repos.Add(new("app", _dir["link/.git"], [("", _dir["link"])], []));
        m.Agents.Add(new("x", [new(_dir["link/sub"], true)], []));
        await m.StartAsync();
        _dir.Write("real/sub/deep/x", "1");
        var (repos, agents) = await m.TakeAsync();
        Assert.Equal("Status[main]", repos["app"]);
        Assert.Contains(_dir["link/sub/deep"], agents["x"].Folders);
        Directory.Delete(_dir["link"]); // only the link, else the clean-up of the test follows it
    }
}
