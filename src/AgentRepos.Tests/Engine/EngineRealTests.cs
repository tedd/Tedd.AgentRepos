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
    public void Dispose() => _dir.Dispose();

    TrackerEngine Create(IReadOnlyList<RepoConfig> repos)
    {
        var settings = new SettingsStore(_dir["data/settings.json"]);
        if (settings.Current.Repos.Count == 0) settings.Update(s => s with { Repos = [.. repos] });
        var index = new IndexStore(_dir["data/index.db"]);
        var e = new TrackerEngine(settings, index, GitRepo.Reader(_dir), new ChangeMonitor(index), new Attributor(), [], Quick with { Notice = TimeSpan.FromSeconds(1), CatchUp = TimeSpan.FromSeconds(6) }, Home(_dir));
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
}
