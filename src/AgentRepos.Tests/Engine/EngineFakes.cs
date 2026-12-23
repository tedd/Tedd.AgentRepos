using System.Collections.Concurrent;
using AgentRepos.Core.Agents;
using AgentRepos.Core.Engine;
using AgentRepos.Core.Git;
using AgentRepos.Core.Model;
using AgentRepos.Core.Monitoring;
using AgentRepos.Core.Storage;
using AgentRepos.Core.Tracking;

namespace AgentRepos.Tests.Engine;

/// <summary>A change monitor that reports only what the test tells it.</summary>
sealed class FakeMonitor : IChangeMonitor
{
    public event Action<RepoChange>? RepoChanged;
    public event Action<AgentChange>? AgentChanged;
    public IReadOnlyList<VolumeStatus> Status => [];
    public volatile MonitorTargets? Targets;
    public int Saved, FailNext;
    public Task SetTargetsAsync(MonitorTargets t, CancellationToken ct)
    {
        if (Interlocked.Decrement(ref FailNext) >= 0) throw new IOException("The volume cannot be opened.");
        Targets = t;
        return Task.CompletedTask;
    }
    public void SavePositions() => Interlocked.Increment(ref Saved);
    public void Tell(string repo, RefreshScope scope) => RepoChanged?.Invoke(new(repo, scope));
    public void TellAgent(string agent, params string[] folders) => AgentChanged?.Invoke(new(agent, false, folders, []));
    public ValueTask DisposeAsync() => default;
}

/// <summary>An agent whose sync can fail, and that can have chats in some folders.</summary>
sealed class FakeSource(string id) : IAgentSource
{
    public volatile bool Found = true;
    public int FailNext;
    public readonly ConcurrentQueue<SyncRequest> Requests = [];
    public string[] ChatFolders = [];
    public string AgentId => id;
    public AgentProbe Probe() => new(Found, "test");
    public IReadOnlyList<AgentWatch> Watches => [];
    public IReadOnlyList<string> PolledFiles => [];
    public IReadOnlyList<LiveSession> GetLiveSessions() => [];
    public Task SyncAsync(IAgentIndex index, SyncRequest r, IProgress<SyncProgress>? p, CancellationToken ct)
    {
        Requests.Enqueue(r);
        if (Interlocked.Decrement(ref FailNext) >= 0) throw new IOException("The database is locked.");
        var b = new ImportBatch();
        foreach (var (f, i) in ChatFolders.Select((f, i) => (f, i)))
        {
            b.Conversations.Add(new() { SourceId = "chat-" + i, Title = "Chat " + i, Folder = f, LastActiveAt = DateTimeOffset.UtcNow });
            b.Messages.Add(new("chat-" + i, "m1", 1, MessageRole.User, "Do the work", DateTimeOffset.UtcNow));
            b.Paths.Add(new("chat-" + i, f, PathUse.WorkingFolder, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 1));
        }
        if (!b.IsEmpty) index.Commit(b);
        return Task.CompletedTask;
    }
}

/// <summary>Counts the attributions of each repository, and can stop one of them for a while.</summary>
sealed class FakeAttributor : IAttributor
{
    readonly Attributor _real = new();
    public readonly ConcurrentDictionary<string, int> Runs = new();
    public Action<RepoSnapshot>? Before;
    public IReadOnlyDictionary<string, ItemAttribution> Attribute(RepoSnapshot s, IReadOnlyList<CommitInfo> o, IEvidenceStore e)
    {
        Runs.AddOrUpdate(s.RepoId, 1, (_, n) => n + 1);
        Before?.Invoke(s);
        return _real.Attribute(s, o, e);
    }
}

/// <summary>Invented repositories. Like the real reader it reads only the parts in the scope and takes the rest from the last snapshot.</summary>
sealed class FakeReader : IRepoReader
{
    /// <summary>What is on the disk now. The test changes it.</summary>
    public readonly ConcurrentDictionary<string, RepoSnapshot> Disk = new();
    public readonly ConcurrentQueue<(string Repo, RefreshScope Scope, bool Known)> Reads = [];
    public readonly ConcurrentQueue<IReadOnlyList<string>> OrphanRoots = [];
    /// <summary>Repositories that cannot be read now.</summary>
    public readonly ConcurrentDictionary<string, RepoState> Broken = new();
    /// <summary>Ids of worktrees whose status cannot be read now.</summary>
    public readonly ConcurrentDictionary<string, bool> BadStatus = new();
    public Func<string, Task>? BeforeRead;
    public Func<RepoSnapshot, Task<RepoSnapshot>>? Resolve;
    public Func<string, IReadOnlyList<string>>? Noise;

    public async Task<RepoSnapshot> ReadAsync(RepoConfig r, RepoSnapshot? p, RefreshScope s, IMergeCache m, CancellationToken ct)
    {
        Reads.Enqueue((r.Id, s, p is not null));
        if (BeforeRead is not null) await BeforeRead(r.Id);
        if (Broken.TryGetValue(r.Id, out var bad))
            return bad == RepoState.Error && p is not null ? p with { State = bad, Error = "git did not finish." } : new() { RepoId = r.Id, Path = r.Path, State = bad, Error = "The folder does not exist.", ScannedAt = DateTimeOffset.UtcNow };
        var disk = Disk[r.Id];
        var parts = p is null || (s.Parts & (RefreshParts.Refs | RefreshParts.Worktrees)) != 0 ? disk : p;
        return parts with
        {
            State = RepoState.Ok, Error = null, ScannedAt = DateTimeOffset.UtcNow,
            Worktrees = [.. parts.Worktrees.Select(w =>
            {
                var was = p?.Worktrees.FirstOrDefault(x => x.Id == w.Id);
                if (!w.Exists) return w with { Work = null };
                if (!s.Parts.HasFlag(RefreshParts.Status) || s.WorktreeIds?.Contains(w.Id) == false) return w with { Work = was?.Work, StatusError = was?.StatusError };
                return BadStatus.ContainsKey(w.Id) ? w with { Work = was?.Work, StatusError = "The index is locked." } : w with { Work = disk.Worktrees.FirstOrDefault(x => x.Id == w.Id)?.Work, StatusError = null };
            })]
        };
    }

    public Task<RepoSnapshot> ResolveMergesAsync(RepoConfig r, RepoSnapshot s, IMergeCache m, CancellationToken ct) => Resolve is not null ? Resolve(s) : Task.FromResult(s);
    public Task<RepoIdentity> IdentifyAsync(string path, CancellationToken ct) => Task.FromResult(new RepoIdentity(RepoState.Ok, path, path + "/.git", null, null, [], null));
    public Task<IReadOnlyList<CommitInfo>> ReadCommitsAsync(RepoSnapshot s, string tip, int max, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<CommitInfo>>(s.State == RepoState.Ok ? [new(tip, [], DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "Test Person", "person@example.invalid", "Work")] : []);
    public Task<IReadOnlyList<CommitInfo>> ReadOpenCommitsAsync(RepoSnapshot s, CancellationToken ct) => Task.FromResult<IReadOnlyList<CommitInfo>>([]);
    public Task<IReadOnlyList<string>> FindRepositoriesAsync(string f, int d, CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>([]);
    public Task<IReadOnlyList<string>> FindTrackedNoiseAsync(string p, IReadOnlyList<string> n, CancellationToken ct) => Task.FromResult(Noise?.Invoke(p) ?? []);
    public IReadOnlyList<OrphanFolder> FindOrphans(IEnumerable<(string Root, string? Agent)> r, CancellationToken ct) { OrphanRoots.Enqueue([.. r.Select(x => x.Root)]); return []; }

    public int Count(string repo) => Reads.Count(r => r.Repo == repo);
}

/// <summary>An engine with short waiting times, invented repositories and a real index.</summary>
sealed class EngineHarness : IDisposable
{
    public static readonly EngineTimes Quick = new()
    {
        Tick = Ms(40), Save = Ms(150), Look = Ms(200), Retry = [Ms(80), Ms(200), Ms(400)], RetrySync = [Ms(80), Ms(200)], Map = Ms(100), MapPause = Ms(100), Notice = Ms(150), CatchUp = Ms(600), CatchUpLimit = TimeSpan.FromSeconds(60)
    };
    static TimeSpan Ms(int n) => TimeSpan.FromMilliseconds(n);

    /// <summary>Instead of the folders of the user, which no test may read.</summary>
    public static AgentPaths Home(TestFolder dir) => new(dir["home"], dir["home/roaming"], dir["home/local"]);

    public readonly TestFolder Dir = new();
    public FakeMonitor Monitor = new();
    public readonly FakeReader Git = new();
    public readonly FakeAttributor Attributor = new();
    public readonly List<IAgentSource> Sources = [];
    public readonly ConcurrentQueue<Notice> Notices = [];
    public void Dispose() => Dir.Dispose();

    /// <summary>A new engine on the same data, as after a restart of the app.</summary>
    public TrackerEngine Create(EngineTimes? times = null)
    {
        var settings = new SettingsStore(Dir["data/settings.json"]);
        if (settings.Current.Repos.Count == 0) settings.Update(s => s with { Repos = [.. Git.Disk.Values.OrderBy(d => d.RepoId).Select(d => new RepoConfig { Id = d.RepoId, Path = d.Path })] });
        var e = new TrackerEngine(settings, new IndexStore(Dir["data/index.db"]), Git, Monitor, Attributor, Sources, times ?? Quick, Home(Dir));
        e.NoticeRaised += Notices.Enqueue;
        return e;
    }

    public async Task<TrackerEngine> StartAsync(EngineTimes? times = null)
    {
        var e = Create(times);
        var read = Git.Disk.Keys.ToDictionary(id => id, Git.Count);
        e.Start();
        await Until(() => e.Repos.All(r => Git.Count(r.Config.Id) > read.GetValueOrDefault(r.Config.Id)), "first scan");
        await IdleAsync(e);
        return e;
    }

    /// <summary>One complete run of the app, so that the next engine starts from the saved data.</summary>
    public async Task RunOnceAsync() { await using var e = await StartAsync(); await Until(() => Monitor.Targets is not null, "targets"); }

    public void Add(string id, params WorktreeInfo[] trees) => Git.Disk[id] = new()
    {
        RepoId = id, Path = Dir["repos/" + id], CommonDir = Dir["repos/" + id + "/.git"], State = RepoState.Ok, LocalBranches = ["main"], RemoteUrl = "https://example.invalid/" + id,
        Branches = [Branch("main") with { Merge = MergeState.Integration }, .. trees.Where(t => t.Branch is not null and not "main").Select(t => Branch(t.Branch!, t.Id))],
        Worktrees = [new() { Id = "", Path = Dir["repos/" + id], IsMain = true, Branch = "main", Head = Oid(1), Work = Clean }, .. trees]
    };

    public void Change(string repo, Func<RepoSnapshot, RepoSnapshot> change) => Git.Disk[repo] = change(Git.Disk[repo]);
    public void ChangeTree(string repo, string id, Func<WorktreeInfo, WorktreeInfo> change) => Change(repo, s => s with { Worktrees = [.. s.Worktrees.Select(w => w.Id == id ? change(w) : w)] });

    public static readonly WorkingState Clean = new() { ReadAt = DateTimeOffset.UtcNow };
    public static WorkingState Dirty(DateTimeOffset? newest = null, int files = 1) => new() { Untracked = files, Total = files, Files = [new("new.txt", '?', newest)], NewestChange = newest, ReadAt = DateTimeOffset.UtcNow };
    public static string Oid(int n) => n.ToString("x8") + new string('a', 32);
    public static BranchInfo Branch(string name, string? worktree = null) => new() { Name = name, Tip = Oid(name.Length + 1), Ahead = 1, Unpushed = 1, Merge = MergeState.NotMerged, WorktreeId = worktree, TipSubject = "Work on " + name };
    public WorktreeInfo Tree(string id, WorkingState? work = null) => new() { Id = id, Path = Dir["trees/" + id], Branch = "agent/" + id, Head = Oid(id.Length), Work = work ?? Clean };

    public static async Task IdleAsync(TrackerEngine e)
    {
        await Until(() => e.ScansRunning == 0 && e.Repos.All(r => r.Snapshot.State != RepoState.NotScanned && !e.IsScanning(r.Config.Id)) && e.Agents.All(a => !a.Syncing), "idle");
    }

    /// <summary>The changes of the closed time are all read, and from now on a change is a new one.</summary>
    public static Task WatchingAsync(TrackerEngine e) => Until(() => e.Coverage.Reading == 0, "end of the start");

    public static async Task Until(Func<bool> done, string what)
    {
        for (int i = 0; i < 1200; i++) { if (done()) return; await Task.Delay(25, TestContext.Current.CancellationToken); }
        Assert.Fail("Timeout: " + what);
    }

    /// <summary>For the proof that something does not happen.</summary>
    public static Task QuietAsync(int ms = 700) => Task.Delay(ms, TestContext.Current.CancellationToken);
}
