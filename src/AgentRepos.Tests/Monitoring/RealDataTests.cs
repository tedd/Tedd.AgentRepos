using System.Diagnostics;
using AgentRepos.Core.Agents;
using AgentRepos.Core.Git;
using AgentRepos.Core.Model;
using AgentRepos.Core.Monitoring;

namespace AgentRepos.Tests.Monitoring;

/// <summary>
/// Measurements on the repositories below the folders in AGENTREPOS_REAL_ROOTS (separated by ';') and on the agent data of the user.
/// Everything is read-only. Prints only counts and times.
/// </summary>
public sealed class RealDataTests(ITestOutputHelper output)
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static MonitorTargets Discover()
    {
        var repos = new List<RepoTarget>();
        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        void Find(string folder, int depth)
        {
            var git = Path.Combine(folder, ".git");
            if (Directory.Exists(git))
            {
                var worktrees = new List<(string, string)> { ("", folder) };
                if (Directory.Exists(git + @"\worktrees"))
                    foreach (var a in Directory.EnumerateDirectories(git + @"\worktrees", "*", options))
                        if (File.Exists(a + @"\gitdir") && Path.GetDirectoryName(File.ReadAllText(a + @"\gitdir").Trim()) is { } w && Directory.Exists(w)) worktrees.Add((Path.GetFileName(a), w));
                repos.Add(new(repos.Count.ToString(), git, worktrees, []));
                return;
            }
            if (depth > 0) foreach (var d in Directory.EnumerateDirectories(folder, "*", options)) Find(d, depth - 1);
        }
        var roots = Environment.GetEnvironmentVariable("AGENTREPOS_REAL_ROOTS")?.Split(';', StringSplitOptions.RemoveEmptyEntries);
        Assert.SkipWhen(roots is null, "AGENTREPOS_REAL_ROOTS is not set");
        foreach (var r in roots!) Find(r, 2);
        var p = AgentPaths.Current;
        return new(repos,
        [
            new(AgentIds.Claude, [new(p.UserProfile + @"\.claude\projects", true), new(p.UserProfile + @"\.claude\sessions", false), new(p.AppData + @"\Claude\claude-code-sessions", true)], []),
            new(AgentIds.Codex, [new(p.UserProfile + @"\.codex\sessions", true)], [p.UserProfile + @"\.codex\state_5.sqlite"]),
            new(AgentIds.Cursor, [new(p.UserProfile + @"\.cursor\chats", true)], [p.AppData + @"\Cursor\User\globalStorage\state.vscdb"]),
            new(AgentIds.Antigravity, [new(p.UserProfile + @"\.gemini\antigravity", true)], [p.UserProfile + @"\.gemini\antigravity\conversation_summaries.db"]),
        ]);
    }

    static string Count(MonitorTargets t) => $"{t.Repos.Count} repositories, {t.Repos.Sum(r => r.Worktrees.Count)} worktrees, {t.Agents.Sum(a => a.Watches.Count)} agent folders, {t.Agents.Sum(a => a.PolledFiles.Count)} polled files";

    [Fact(Explicit = true)]
    public async Task Idle_cost_for_60_seconds()
    {
        var targets = Discover();
        await using var m = new ChangeMonitor(new MemoryState());
        int repoEvents = 0, agentEvents = 0, heavy = 0;
        m.RepoChanged += c => { Interlocked.Increment(ref repoEvents); if (c.Scope.WorktreeIds is null && c.Scope.Parts.HasFlag(RefreshParts.Status)) Interlocked.Increment(ref heavy); };
        m.AgentChanged += _ => Interlocked.Increment(ref agentEvents);
        using var self = Process.GetCurrentProcess();
        var t = Stopwatch.StartNew(); var cpu = self.TotalProcessorTime;
        await m.SetTargetsAsync(targets, Ct);
        self.Refresh();
        output.WriteLine($"{Count(targets)} on {m.Status.Count} volumes. First targets: {t.ElapsedMilliseconds} ms, CPU {(self.TotalProcessorTime - cpu).TotalMilliseconds:F0} ms");
        await Task.Delay(TimeSpan.FromSeconds(10), Ct);
        output.WriteLine($"First 10 s: {repoEvents} repository events, {agentEvents} agent events");
        (repoEvents, agentEvents, heavy) = (0, 0, 0);

        t.Restart();
        await m.SetTargetsAsync(targets with { Repos = [.. targets.Repos.Skip(1)] }, Ct);
        output.WriteLine($"One repository less: {t.ElapsedMilliseconds} ms"); t.Restart();
        await m.SetTargetsAsync(targets, Ct);
        output.WriteLine($"And back: {t.ElapsedMilliseconds} ms"); t.Restart();
        await m.SetTargetsAsync(targets, Ct);
        output.WriteLine($"No difference: {t.ElapsedMilliseconds} ms");
        await Task.Delay(TimeSpan.FromSeconds(3), Ct);

        (repoEvents, agentEvents, heavy) = (0, 0, 0);
        var before = m.Journals.Select(j => (j.Volume, j.RecordsRead, j.Wakeups, j.FoldersResolved)).ToList();
        GC.Collect(); self.Refresh(); cpu = self.TotalProcessorTime; long allocated = GC.GetTotalAllocatedBytes(); t.Restart();
        await Task.Delay(TimeSpan.FromSeconds(60), Ct);
        self.Refresh();
        var used = self.TotalProcessorTime - cpu;
        output.WriteLine($"60 s: CPU {used.TotalMilliseconds:F0} ms = {used / t.Elapsed * 100:F2} % of one core, {(GC.GetTotalAllocatedBytes() - allocated) >> 10} KB allocated, {repoEvents} repository events ({heavy} for all worktrees), {agentEvents} agent events");
        output.WriteLine($"Process: {self.PrivateMemorySize64 >> 20} MB private, {self.WorkingSet64 >> 20} MB working set, {GC.GetTotalMemory(true) >> 10} KB managed, {self.Threads.Count} threads");
        foreach (var (j, b) in m.Journals.Zip(before)) output.WriteLine($"  {j.Volume} {j.RecordsRead - b.RecordsRead} records, {j.Wakeups - b.Wakeups} wake-ups, {j.FoldersResolved - b.FoldersResolved} folders resolved, {j.CachedFolders} cached");
        t.Restart();
        await m.DisposeAsync();
        output.WriteLine($"Stopped in {t.ElapsedMilliseconds} ms");
    }

    [Theory(Explicit = true)]
    [InlineData(16)] [InlineData(64)] [InlineData(256)] [InlineData(1024)]
    public async Task Catch_up(int megabytes)
    {
        var targets = Discover();
        var state = new MemoryState();
        await using (var m = new ChangeMonitor(state, new() { RepoQuiet = TimeSpan.Zero, AgentQuiet = TimeSpan.Zero }))
        {
            await m.SetTargetsAsync(targets, Ct);
            await MonitorHarness.Until(() => m.IsIdle && m.Journals.All(j => j.Position is not null), "start");
            m.SavePositions();
        }
        foreach (var (volume, text) in state.Positions.ToArray())
        {
            var p = JournalPosition.Parse(text)!;
            var one = new MemoryState();
            one.Save(volume, (p with { Usn = (p.Usn - ((long)megabytes << 20)) & ~4095L }).ToString());
            int all = 0; var changed = new HashSet<string>();
            await using var m = new ChangeMonitor(one, new() { MaxCatchUp = long.MaxValue });
            m.RepoChanged += c => { lock (changed) { changed.Add(c.RepoId); if (c.Scope == RefreshScope.Everything) all++; } };
            using var self = Process.GetCurrentProcess(); var cpu = self.TotalProcessorTime; var t = Stopwatch.StartNew();
            await m.SetTargetsAsync(targets, Ct);
            var j = m.Journals.Single(j => j.Volume == volume);
            await MonitorHarness.Until(() => j.Position?.Usn >= p.Usn, "catch-up");
            self.Refresh();
            output.WriteLine($"{volume} {megabytes} MB: {t.Elapsed.TotalSeconds:F2} s, CPU {(self.TotalProcessorTime - cpu).TotalSeconds:F2} s (with the other volumes), {j.RecordsRead} records, {j.FoldersResolved} folders resolved, {j.CachedFolders} cached");
        }
    }

    /// <summary>The reader opens a new folder for a moment to learn its path. Does this disturb a program that renames and deletes at the same time?</summary>
    [Theory(Explicit = true)] [InlineData(false)] [InlineData(true)]
    public async Task Disturbance_of_other_programs(bool monitor)
    {
        using var dir = new TestFolder();
        Directory.CreateDirectory(dir["repo/src"]);
        await using var m = new ChangeMonitor(new MemoryState());
        if (monitor) await m.SetTargetsAsync(new([new("r", dir["repo/.git"], [("", dir["repo"])], [])], [new("x", [new(dir["repo"], true)], [])]), Ct);
        int rename = 0, delete = 0, replace = 0, n = 0;
        var t = Stopwatch.StartNew();
        File.WriteAllText(dir["repo/target.json"], "x");
        var made = new Queue<(TimeSpan At, string Path)>();
        for (; t.Elapsed < TimeSpan.FromSeconds(40); n++)
        {
            var a = dir[$"repo/src/{n}"];
            for (int i = 0; i < 5; i++) { Directory.CreateDirectory($@"{a}\{i}\deep"); File.WriteAllText($@"{a}\{i}\deep\f", "x"); }
            made.Enqueue((t.Elapsed, a));
            // The reader opens a folder about 250 ms after it was made, thus this is the worst moment.
            while (made.Count > 0 && t.Elapsed - made.Peek().At > TimeSpan.FromMilliseconds(260))
            {
                a = made.Dequeue().Path;
                try { Directory.Move(a, a + "b"); a += "b"; } catch (IOException) { rename++; }
                try { Directory.Delete(a, true); } catch (IOException) { delete++; }
            }
            File.WriteAllText(dir["repo/target.json.tmp"], "y");
            try { File.Move(dir["repo/target.json.tmp"], dir["repo/target.json"], true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { replace++; }
        }
        output.WriteLine($"monitor {monitor}: {n} rounds, {(monitor ? m.Journals.Single().FoldersResolved : 0)} folders opened by the reader, failed: {rename} renames, {delete} deletions, {replace} replacements");
    }
}
