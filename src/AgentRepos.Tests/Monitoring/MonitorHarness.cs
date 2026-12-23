using System.Collections.Concurrent;
using System.Diagnostics;
using AgentRepos.Core.Git;
using AgentRepos.Core.Model;
using AgentRepos.Core.Monitoring;

namespace AgentRepos.Tests.Monitoring;

public sealed class MemoryState : IMonitorState
{
    public ConcurrentDictionary<string, string> Positions { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string? Load(string volume) => Positions.GetValueOrDefault(volume);
    public void Save(string volume, string position) => Positions[volume] = position;
}

internal sealed class AgentSeen
{
    public bool Full;
    public HashSet<string> Folders { get; } = [];
    public HashSet<string> Files { get; } = [];
}

/// <summary>A monitor on real folders, with one more agent as marker: when a change in its newest folder was reported, everything before it was read.</summary>
internal sealed class MonitorHarness : IAsyncDisposable
{
    static readonly TimeSpan s_limit = TimeSpan.FromSeconds(60);
    readonly Lock _gate = new();
    readonly Dictionary<string, RefreshScope> _repoChanges = [];
    readonly Dictionary<string, AgentSeen> _agentChanges = [];
    readonly MonitorOptions _options;
    int _marker;

    public TestFolder Dir { get; }
    public MemoryState State { get; }
    public ChangeMonitor Monitor { get; }
    public List<RepoTarget> Repos { get; } = [];
    public List<AgentTarget> Agents { get; } = [];

    public MonitorHarness(TestFolder dir, bool fileWatcher = false, MemoryState? state = null, Func<MonitorOptions, MonitorOptions>? options = null)
    {
        Dir = dir; State = state ?? new();
        _options = new() { RepoQuiet = TimeSpan.FromMilliseconds(150), AgentQuiet = TimeSpan.FromMilliseconds(150), Coalesce = TimeSpan.FromMilliseconds(50), FolderCheck = TimeSpan.FromMilliseconds(500), PollInterval = TimeSpan.FromMilliseconds(200), UseFileWatcher = fileWatcher };
        Monitor = new(State, options is null ? _options : options(_options));
        Monitor.RepoChanged += c => { lock (_gate) _repoChanges[c.RepoId] = _repoChanges.TryGetValue(c.RepoId, out var s) ? s.Merge(c.Scope) : c.Scope; };
        Monitor.AgentChanged += c =>
        {
            lock (_gate)
            {
                if (!_agentChanges.TryGetValue(c.AgentId, out var seen)) _agentChanges[c.AgentId] = seen = new();
                seen.Full |= c.Full; seen.Folders.UnionWith(c.Folders); seen.Files.UnionWith(c.Files);
            }
        };
        Directory.CreateDirectory(Dir["marker"]);
        Agents.Add(new("marker", [new(Dir["marker"], true)], []));
    }

    /// <summary>Sets the targets and drops the reports of the start.</summary>
    public async Task StartAsync() { await SetAsync(); await TakeAsync(); }

    public Task SetAsync() => Monitor.SetTargetsAsync(new([.. Repos], [.. Agents]), TestContext.Current.CancellationToken);

    public static async Task Until(Func<bool> condition, string what)
    {
        var t = Stopwatch.StartNew();
        while (!condition())
        {
            if (t.Elapsed > s_limit) throw new TimeoutException(what);
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>Everything that was reported since the last call, after all changes until now are read and reported.</summary>
    public async Task<(IReadOnlyDictionary<string, string> Repos, IReadOnlyDictionary<string, AgentSeen> Agents)> TakeAsync()
    {
        // The journal has all changes of the volume in one order. File watchers of two folders have no common order, thus two rounds.
        for (int i = 0; i < (Monitor.Journals.Count == 0 ? 2 : 1); i++)
        {
            for (bool found = false; !found;)
            {
                var folder = Path.GetDirectoryName(Dir.Write($"marker/{++_marker}/file", "x"))!;
                await Until(() =>
                {
                    lock (_gate)
                    {
                        if (!_agentChanges.TryGetValue("marker", out var d)) return false;
                        found = d.Folders.Contains(folder);
                        if (!found && !d.Full) return false;
                        // A full report names no folders, so it says nothing about the time: mark again.
                        return _agentChanges.Remove("marker");
                    }
                }, "The marker was not reported");
            }
            await Until(() => Monitor.IsIdle, "The monitor is not idle");
        }
        lock (_gate)
        {
            _agentChanges.Remove("marker");
            var r = (_repoChanges.ToDictionary(x => x.Key, x => Text(x.Value)), _agentChanges.ToDictionary());
            _repoChanges.Clear(); _agentChanges.Clear();
            return r;
        }
    }

    /// <summary>For example "Refs, Status[main,a]" or "All". Empty when nothing was reported.</summary>
    public async Task<string> TakeRepoAsync(string id = "app") => (await TakeAsync()).Repos.GetValueOrDefault(id, "");

    static string Text(RefreshScope s) => s.Parts == RefreshParts.All && s.WorktreeIds is null ? "All"
        : s.Parts + (s.Parts.HasFlag(RefreshParts.Status) ? "[" + (s.WorktreeIds is null ? "*" : string.Join(',', s.WorktreeIds.Select(w => w == "" ? "main" : w).Order())) + "]" : "");

    /// <summary>A repository with one commit. Its target has the worktrees that exist now.</summary>
    public string NewRepo(string name = "app", bool reftable = false, params string[] ignored)
    {
        var path = Dir[name];
        Directory.CreateDirectory(path);
        Git(path, reftable ? ["init", "-q", "-b", "main", "--ref-format=reftable"] : ["init", "-q", "-b", "main"]);
        Dir.Write(name + "/a.txt", "one");
        Git(path, "add", "."); Git(path, "commit", "-qm", "first");
        Repos.Add(new(name, Dir[name + "/.git"], [("", path)], [.. ignored.Select(f => ("", f))]));
        return path;
    }

    public string AddWorktree(string id, string repo = "app")
    {
        var path = Dir["wt/" + id];
        Git(Dir[repo], "worktree", "add", "-q", "-b", "work/" + id, path);
        Update(repo);
        return path;
    }

    /// <summary>Reads the worktrees of the repository again, as the app does after a change.</summary>
    public void Update(string repo = "app")
    {
        int i = Repos.FindIndex(r => r.RepoId == repo);
        var linked = Directory.Exists(Dir[repo + "/.git/worktrees"]) ? Directory.GetDirectories(Dir[repo + "/.git/worktrees"]) : [];
        Repos[i] = Repos[i] with
        {
            Worktrees = [("", Dir[repo]), .. linked.Select(a => (Path.GetFileName(a), Path.GetDirectoryName(File.ReadAllText(Path.Combine(a, "gitdir")).Trim())!)).Where(w => Directory.Exists(w.Item2))]
        };
    }

    public static string Git(string folder, params string[] args)
    {
        var info = new ProcessStartInfo("git") { WorkingDirectory = folder, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var a in (string[])["-c", "gc.auto=0", "-c", "maintenance.auto=false", "-c", "core.autocrlf=false", .. args]) info.ArgumentList.Add(a);
        foreach (var (k, v) in new Dictionary<string, string>
        {
            ["GIT_CONFIG_GLOBAL"] = "NUL", ["GIT_CONFIG_NOSYSTEM"] = "1", ["GIT_TERMINAL_PROMPT"] = "0",
            ["GIT_AUTHOR_NAME"] = "Test", ["GIT_AUTHOR_EMAIL"] = "test@example.invalid", ["GIT_COMMITTER_NAME"] = "Test", ["GIT_COMMITTER_EMAIL"] = "test@example.invalid"
        }) info.Environment[k] = v;
        using var p = Process.Start(info)!;
        var error = p.StandardError.ReadToEndAsync();
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return p.ExitCode == 0 ? output : throw new InvalidOperationException($"git {args[0]}: {error.Result}");
    }

    public ValueTask DisposeAsync() => Monitor.DisposeAsync();
}
