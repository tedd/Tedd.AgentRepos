using AgentRepos.Core.Monitoring;

namespace AgentRepos.Tests.Monitoring;

// Inside of the namespace, because "Git" is also a namespace of the tests.
using static AgentRepos.Tests.Monitoring.MonitorHarness;

/// <summary>Start, saved positions, changes of the targets, and the end.</summary>
public sealed class ChangeMonitorLifeTests : IDisposable
{
    readonly TestFolder _dir = new();
    readonly string _volume;
    public ChangeMonitorLifeTests() => _volume = Path.GetPathRoot(_dir.Path)!;
    public void Dispose() => _dir.Dispose();

    [Fact]
    public async Task Changes_while_the_app_was_closed_are_reported_at_the_start()
    {
        var state = new MemoryState();
        await using (var m = new MonitorHarness(_dir, state: state))
        {
            m.NewRepo("app"); m.NewRepo("same"); m.AddWorktree("a"); m.AddWorktree("gone");
            await m.StartAsync();
            m.Monitor.SavePositions();
            Assert.Single(state.Positions);
        }
        Git(_dir["app"], "branch", "later");
        _dir.Write("wt/a/later.txt", "x");
        Directory.Delete(_dir["wt/gone"], true);
        await using (var m = new MonitorHarness(_dir, state: state))
        {
            foreach (var r in (string[])["app", "same"]) m.Repos.Add(new(r, _dir[r + "/.git"], r == "app" ? [("", _dir[r]), ("a", _dir["wt/a"]), ("gone", _dir["wt/gone"])] : [("", _dir[r])], []));
            await m.SetAsync();
            var (repos, _) = await m.TakeAsync();
            Assert.Equal("Refs, Worktrees, Status[a]", repos["app"]);
            Assert.False(repos.ContainsKey("same"));
        }
    }

    [Fact]
    public async Task A_position_is_not_saved_past_a_change_that_was_not_raised()
    {
        var state = new MemoryState();
        await using (var m = new MonitorHarness(_dir, state: state)) { m.NewRepo(); await m.StartAsync(); m.Monitor.SavePositions(); }
        var first = state.Positions.Single().Value;
        var target = new RepoTarget("app", _dir["app/.git"], [("", _dir["app"])], []);

        // This monitor has not raised the change when the positions are saved.
        await using (var m = new MonitorHarness(_dir, state: state, options: o => o with { RepoQuiet = TimeSpan.FromHours(1), RepoLongest = TimeSpan.FromHours(1) }))
        {
            m.Repos.Add(target);
            await m.SetAsync();
            _dir.Write("app/a.txt", "changed");
            await Until(() => !m.Monitor.IsIdle, "The change was not read");
            var read = m.Monitor.Journals.Single().Position!;
            await Until(() => m.Monitor.Journals.Single().Position != read, "The reader stands still"); // the change is behind the position of the reader now
            m.Monitor.SavePositions();
        }
        Assert.True(JournalPosition.Parse(state.Positions.Single().Value)!.Usn >= JournalPosition.Parse(first)!.Usn);
        await using (var m = new MonitorHarness(_dir, state: state)) { m.Repos.Add(target); await m.SetAsync(); Assert.Equal("Status[main]", await m.TakeRepoAsync()); }

        // The same while a handler still runs.
        using var go = new ManualResetEventSlim();
        await using (var m = new MonitorHarness(_dir, state: state))
        {
            m.Repos.Add(target);
            await m.StartAsync();
            m.Monitor.SavePositions();
            bool inside = false;
            m.Monitor.RepoChanged += c => { if (c.RepoId == "app") { inside = true; go.Wait(TimeSpan.FromMinutes(2)); } };
            _dir.Write("app/a.txt", "changed again");
            await Until(() => inside, "The handler was not called");
            m.Monitor.SavePositions();
        }
        go.Set();
        await using (var m = new MonitorHarness(_dir, state: state)) { m.Repos.Add(target); await m.SetAsync(); Assert.Equal("Status[main]", await m.TakeRepoAsync()); }
    }

    [Theory]
    [InlineData("garbage")] [InlineData("")] [InlineData("other journal")] [InlineData("other volume")] [InlineData("future")] [InlineData("wrapped")] [InlineData("far behind")]
    public async Task A_position_that_does_not_fit_gives_the_full_scope(string what)
    {
        var state = new MemoryState();
        await using (var m = new MonitorHarness(_dir, state: state)) { m.NewRepo(); await m.StartAsync(); m.Monitor.SavePositions(); }
        var p = JournalPosition.Parse(state.Positions[_volume])!;
        if (what == "wrapped")
        {
            using var h = UsnNative.OpenForQuery(_volume);
            Assert.True(JournalReader.Query(h, out var journal, out _));
            Assert.SkipWhen(journal.FirstUsn == 0, "The journal of this drive is new, so nothing in it is overwritten yet.");
        }
        state.Positions[_volume] = what switch
        {
            "other journal" => (p with { JournalId = p.JournalId + 1 }).ToString(),
            "other volume" => (p with { VolumeSerial = p.VolumeSerial + 1 }).ToString(),
            "future" => (p with { Usn = p.Usn + (1L << 40) }).ToString(),
            "wrapped" => (p with { Usn = 0 }).ToString(),
            "far behind" => p.ToString(),
            _ => what
        };
        await using (var m = new MonitorHarness(_dir, state: state, options: o => what == "far behind" ? o with { MaxCatchUp = -1 } : o))
        {
            m.Repos.Add(new("app", _dir["app/.git"], [("", _dir["app"])], []));
            m.Agents.Add(new("x", [new(_dir["agent"], true)], []));
            await m.SetAsync();
            var (repos, agents) = await m.TakeAsync();
            Assert.Equal("All", repos["app"]);
            Assert.True(agents["x"].Full);
            m.Monitor.SavePositions();
            Assert.NotEqual(p with { Usn = 0 }, JournalPosition.Parse(state.Positions[_volume]));
        }
    }

    [Fact]
    public async Task While_a_full_scope_is_pending_no_position_is_saved()
    {
        await using var m = new MonitorHarness(_dir, options: o => o with { RepoQuiet = TimeSpan.FromHours(1), RepoLongest = TimeSpan.FromHours(1) });
        m.NewRepo();
        await m.SetAsync();
        await Until(() => m.Monitor.Journals.Single().Position is not null && !m.Monitor.IsIdle, "The reader did not start");
        m.Monitor.SavePositions();
        Assert.Empty(m.State.Positions);
    }

    static T Field<T>(object o, string name) => (T)o.GetType().GetField(name, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(o)!;

    [Fact]
    public async Task A_journal_that_was_made_again_gives_the_full_scope_and_goes_on()
    {
        await using var m = new MonitorHarness(_dir);
        m.NewRepo();
        await m.StartAsync();
        var journal = m.Monitor.Journals.Single();
        // With a wrong id Windows returns the same error as for a journal that was deleted and created.
        typeof(JournalReader).GetField("_journalId", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.SetValue(journal, 1UL);
        Assert.Equal("All", await m.TakeRepoAsync());
        Assert.Same(journal, m.Monitor.Journals.Single());
        _dir.Write("app/a.txt", "x");
        Assert.Equal("Status[main]", await m.TakeRepoAsync());
    }

    [Fact]
    public async Task A_journal_that_is_lost_is_replaced_by_the_file_watcher_and_tried_again()
    {
        await using var m = new MonitorHarness(_dir);
        var app = m.NewRepo();
        m.Agents.Add(new("x", [new(_dir["agent"], true)], []));
        await m.StartAsync();
        Field<Microsoft.Win32.SafeHandles.SafeFileHandle>(m.Monitor.Journals.Single(), "_sync").Dispose();
        _dir.Write("wake up", "x");
        await Until(() => m.Monitor.Journals.Count == 0, "The loss was not found");
        var status = m.Monitor.Status.Single();
        Assert.Equal(("File watcher", "The change journal of this drive cannot be read. Changes are seen only while the app runs."), (status.Method, status.Problem));
        var (repos, agents) = await m.TakeAsync();
        Assert.Equal("All", repos["app"]); Assert.True(agents["x"].Full);
        Git(app, "branch", "x");
        Assert.Equal("Refs", await m.TakeRepoAsync());
        // The next change of the targets tries the journal again. Changes between both readers are not known, thus the full scope.
        await m.SetAsync();
        Assert.Equal(("Change journal", null), (m.Monitor.Status.Single().Method, m.Monitor.Status.Single().Problem));
        Assert.Equal("All", await m.TakeRepoAsync());
    }

    [Fact]
    public async Task Lost_events_of_the_file_watcher_give_the_full_scope()
    {
        await using var m = new MonitorHarness(_dir, fileWatcher: true);
        m.NewRepo(); m.NewRepo("other");
        await m.StartAsync();
        var volume = Field<System.Collections.IDictionary>(m.Monitor, "_volumes").Values.Cast<object>().Single();
        var watchers = Field<Dictionary<(string Path, bool), FileSystemWatcher>>(volume.GetType().GetField("Watcher")!.GetValue(volume)!, "_watchers");
        var app = watchers.Single(w => w.Key.Path.EndsWith("app", StringComparison.Ordinal)).Value;
        typeof(FileSystemWatcher).GetMethod("OnError", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(app, [new ErrorEventArgs(new InternalBufferOverflowException())]);
        var (repos, _) = await m.TakeAsync();
        Assert.Equal("All", repos["app"]);
        Assert.False(repos.ContainsKey("other"));
    }

    [Fact]
    public async Task Nothing_is_lost_while_the_targets_change_all_the_time()
    {
        await using var m = new MonitorHarness(_dir);
        for (int i = 0; i < 40; i++) { Directory.CreateDirectory(_dir[$"r{i}/src"]); m.Repos.Add(new("r" + i, _dir[$"r{i}/.git"], [("", _dir["r" + i])], [])); }
        var all = m.Repos.ToList();
        await m.StartAsync();
        var seen = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>();
        m.Monitor.RepoChanged += c => seen[c.RepoId] = true;
        for (int i = 0; i < 40; i++)
        {
            // r{i} is a target from now on, or was one before. Other targets come and go around it.
            m.Repos.Clear(); m.Repos.AddRange(all.Where((_, n) => n == i || n % 3 == i % 3));
            var set = m.SetAsync();
            _dir.Write($"r{i}/src/file.txt", "x");
            await set;
        }
        m.Repos.Clear(); m.Repos.AddRange(all);
        await m.SetAsync();
        await Until(() => Enumerable.Range(0, 40).All(i => seen.ContainsKey("r" + i)), "Changes were lost");
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task A_handler_that_throws_does_not_stop_anything(bool watcher)
    {
        await using var m = new MonitorHarness(_dir, watcher);
        int calls = 0;
        m.Monitor.RepoChanged += _ => { calls++; throw new InvalidOperationException("handler of the test"); };
        m.NewRepo();
        await m.StartAsync();
        int before = calls;
        _dir.Write("app/a.txt", "x");
        Assert.Equal("Status[main]", await m.TakeRepoAsync());
        Assert.True(calls > before);
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task Stops_within_a_second_also_while_a_handler_runs(bool watcher)
    {
        var m = new MonitorHarness(_dir, watcher);
        m.NewRepo();
        await m.StartAsync();
        using var go = new ManualResetEventSlim();
        bool inside = false;
        m.Monitor.RepoChanged += _ => { inside = true; go.Wait(TimeSpan.FromMinutes(2)); };
        _dir.Write("app/a.txt", "x");
        await Until(() => inside, "The handler was not called");
        var journals = m.Monitor.Journals;
        var t = System.Diagnostics.Stopwatch.StartNew();
        await m.DisposeAsync();
        Assert.True(t.Elapsed < TimeSpan.FromSeconds(1), $"{t.ElapsedMilliseconds} ms");
        Assert.All(journals, j => Assert.True(j.StopAsync().IsCompletedSuccessfully));
        go.Set();
        await m.DisposeAsync(); // a second call does nothing
        await Assert.ThrowsAsync<ObjectDisposedException>(m.SetAsync);
    }

    [Fact]
    public async Task A_missing_drive_is_a_problem_in_plain_words()
    {
        var free = Enumerable.Range('A', 26).Select(c => (char)c + ":\\").Except(DriveInfo.GetDrives().Select(d => d.Name)).Last();
        await using var m = new MonitorHarness(_dir);
        m.Repos.Add(new("app", free + "app\\.git", [("", free + "app")], []));
        await m.StartAsync();
        var status = m.Monitor.Status.ToDictionary(s => s.Volume);
        Assert.Equal(("File watcher", "The drive is not available."), (status[free].Method, status[free].Problem));
        Assert.Equal(("Change journal", null), (status[_volume].Method, status[_volume].Problem));
        // A target that is not used any more also ends its volume.
        m.Repos.RemoveAll(r => r.RepoId == "app");
        await m.SetAsync();
        Assert.Equal(_volume, m.Monitor.Status.Single().Volume);
    }
}
