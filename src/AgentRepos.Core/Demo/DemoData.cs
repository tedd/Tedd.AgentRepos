using System.Security.Cryptography;
using System.Text;
using AgentRepos.Core.Agents;
using AgentRepos.Core.Git;
using AgentRepos.Core.Model;
using AgentRepos.Core.Monitoring;

namespace AgentRepos.Core.Demo;

/// <summary>Invented branches, worktrees and conversations. Only the names of the repositories are real: they are public projects on tedd.no. AGENTREPOS_DEMO=1 shows them, for screenshots and for work on the user interface.</summary>
public static class DemoData
{
    internal static readonly DateTimeOffset Now = DateTimeOffset.Now;
    internal static DateTimeOffset Ago(double days) => Now.AddDays(-days);
    internal static string Oid(string text) => Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(text)));

    /// <param name="Tree">Name of the worktree folder, or null.</param>
    /// <param name="Reason">Why the folder is missing.</param>
    /// <param name="Unread">Why the files of the folder cannot be read.</param>
    /// <param name="Dropped">Commits that a reset or a rebase removed from the branch.</param>
    internal sealed record Item(string Branch, string? Agent, double Created, double Last, int Ahead, int Unpushed, string Subject,
        MergeState Merge = MergeState.NotMerged, string? Tree = null, int Dirty = 0, double DirtyAge = 0, bool Missing = false, string? On = null, bool Conflicts = false, string? Chat = null,
        WorktreeMissing Reason = WorktreeMissing.Deleted, string? Unread = null, int Dropped = 0, string[]? Ignored = null, bool Submodules = false);
    /// <param name="Guessed">The repository has no main, no master and no default branch, so the app takes the branch of the main folder.</param>
    internal sealed record Repo(string Id, string Name, string Local, Item[] Items, int MainDirty = 0, string[]? Stashes = null, bool Hidden = false, bool Guessed = false);

    internal const string Root = @"D:\Code";
    internal static readonly Repo[] Repos =
    [
        new("demo-defrag", "Tedd.Defrag", "main",
        [
            new("claude/retry-locked-files", AgentIds.Claude, 12.2, 11.8, 3, 3, "Retry a move when the file is in use", Tree: "retry-locked-files", Dirty: 7, DirtyAge: 11.6, Chat: "Retry moves of files in use"),
            new("claude/retry-statistics", AgentIds.Claude, 11.9, 11.7, 5, 2, "Count the retries", On: "claude/retry-locked-files", Chat: "Add statistics to the retries"),
            new("codex/hilbert-map", AgentIds.Codex, 6.4, 5.9, 8, 0, "Draw the cluster map as a Hilbert curve", Tree: "hilbert-map", Chat: "Cluster map as a Hilbert curve"),
            new("cursor/map-zoom", AgentIds.Cursor, 3.1, 2.8, 2, 2, "Zoom the map with the mouse wheel", Tree: "map-zoom", Dirty: 3, DirtyAge: 2.7, Chat: "Zoom in the cluster map"),
            new("feature/job-report", AgentIds.Codex, 0.12, 0.02, 4, 4, "Write the result of a job to a report", Tree: "job-report", Dirty: 5, DirtyAge: 0.01, Chat: "Report after each job"),
            new("feature/fragment-count", AgentIds.Antigravity, 21, 20.5, 1, 1, "Count a sparse file as one fragment", Conflicts: true, Chat: "Fragment count differs from Windows"),
            new("pipe-access-4815162342108451623", AgentIds.Jules, 34, 34, 2, 0, "Limit the access to the worker pipe"),
            new("claude/fix-drive-list", AgentIds.Claude, 15, 14.6, 0, 0, "Show drives without a letter", MergeState.MergedBySquash, Tree: "fix-drive-list", Chat: "Some drives are not in the list", Ignored: [".env", "local.settings.json", "traces/"]),
            new("codex/bitmap-cache", AgentIds.Codex, 26, 25, 0, 0, "Cache the volume bitmap", MergeState.Merged, Chat: "Volume bitmap cache"),
            new("feature/cli-json", AgentIds.Claude, 44, 40, 0, 0, "JSON output of the command line", MergeState.MergedByRebase, Tree: "cli-json", Missing: true, Chat: "JSON output of the command line"),
            new("codex/trim-schedule", AgentIds.Codex, 10.5, 10.1, 0, 0, "Start the TRIM once per week", MergeState.Merged, Tree: "trim-schedule", Chat: "TRIM does not start by itself", Unread: "the index file is damaged"),
            new("claude/size-filter", AgentIds.Claude, 7.3, 6.8, 0, 0, "Filter files by size", MergeState.Merged, Chat: "Filter by size", Dropped: 2)
        ], MainDirty: 2, Stashes: ["WIP on main: half of the settings page"]),
        new("demo-tui", "Tedd.TUI", "develop",
        [
            new("claude/frame-limit", AgentIds.Claude, 8.5, 8.1, 6, 6, "Limit the frames per second", Tree: "frame-limit", Dirty: 1, DirtyAge: 8.0, Chat: "Limit the frame rate"),
            new("claude/markdown-tables", AgentIds.Claude, 1.4, 0.03, 2, 2, "Draw Markdown tables", Tree: "markdown-tables", Dirty: 4, DirtyAge: 0.005, Chat: "Tables in the Markdown viewer"),
            new("codex/batch-output", AgentIds.Codex, 17, 16.2, 9, 0, "Write the screen in batches", Chat: "Batch the screen output"),
            new("feature/mouse-input", null, 58, 55, 3, 3, "First sketch of mouse input"),
            new("cursor/fix-list-scroll", AgentIds.Cursor, 9.8, 9.7, 0, 0, "Fix the last row", MergeState.Merged, Chat: "The list skips the last row")
        ], Hidden: true),
        new("demo-commodore", "Tedd.Commodore", "main",
        [
            new("antigravity/cartridges", AgentIds.Antigravity, 5.2, 4.4, 12, 12, "Read cartridge files", Tree: "cartridges", Dirty: 16, DirtyAge: 4.3, Chat: "Cartridge support", Submodules: true),
            new("codex/sid-filter", AgentIds.Codex, 2.2, 2.1, 1, 0, "Correct the SID filter", Chat: "The SID filter sounds too dark"),
            new("claude/crt-picture", AgentIds.Claude, 30, 29, 0, 0, "Picture of an old monitor", MergeState.Merged, Chat: "Picture of an old monitor"),
            new("cursor/memory-view", AgentIds.Cursor, 4.6, 4.5, 3, 0, "Show the memory as a map", Tree: "memory-view", Missing: true, Reason: WorktreeMissing.NoGitFile, Chat: "Memory viewer"),
            new("antigravity/touch-joystick", AgentIds.Antigravity, 13, 12.5, 0, 0, "Joystick for touch screens", MergeState.NoCommits, Tree: "touch-joystick", Missing: true, Reason: WorktreeMissing.NotReachable, Chat: "Joystick on a tablet")
        ]),
        new("demo-llm", "Tedd.LLM", "main", [ new("claude/vulkan-setup", AgentIds.Claude, 0.9, 0.8, 2, 0, "Describe the Vulkan setup", Chat: "Setup guide for Vulkan"),
            new("cursor/what's-new", AgentIds.Cursor, 3.4, 3.3, 1, 1, "Add the page What's new", Chat: "Page with the news") ]),
        new("demo-dns", "Tedd.DNS", "main", [ new("codex/cache-restore", AgentIds.Codex, 19, 18.9, 0, 0, "Restore the cache after a restart", MergeState.Merged, Chat: "DNS cache") ]),
        new("demo-lab", "Tedd.DotNetLab", "site-next", [ new("claude/faster-start", AgentIds.Claude, 16, 15.7, 0, 0, "Load the profiler first", MergeState.Merged, Chat: "The first start is slow") ], Guessed: true)
    ];

    internal static string PathOf(Repo r) => Path.Combine(Root, r.Name);
    internal static string TreePath(Repo r, Item i) => i.Agent switch
    {
        AgentIds.Claude => Path.Combine(PathOf(r), ".claude", "worktrees", i.Tree!),
        AgentIds.Codex => Path.Combine(@"C:\Users\demo\.codex\worktrees", Oid(i.Branch)[..4], r.Name),
        AgentIds.Cursor => Path.Combine(@"C:\Users\demo\.cursor\worktrees", r.Name, i.Tree!),
        _ => Path.Combine(i.Reason == WorktreeMissing.NotReachable ? @"E:\Work" : @"D:\Work", i.Tree!, r.Name)
    };
    internal static readonly string[] Files = ["src/Engine/MoveQueue.cs", "src/Engine/RetryPolicy.cs", "tests/MoveQueueTests.cs", "src/Desktop/MapPage.xaml", "src/Desktop/Totals.cs", "docs/moves.md", "src/appsettings.json",
        "src/Cartridges/CartridgeReader.cs", "src/Cartridges/BankSwitch.cs", "src/Cartridges/Header.cs", "src/Cartridges/Rom.cs", "tests/CartridgeReaderTests.cs", "tests/BankSwitchTests.cs", "assets/cartridge.svg", "src/App.xaml", "notes.txt"];

    public static AppSettings Settings => new()
    {
        Repos = [.. Repos.Select(r => new RepoConfig { Id = r.Id, Path = PathOf(r), LocalBranches = r.Local == "main" || r.Guessed ? [] : [r.Local, "main"] })]
    };

    public static IReadOnlyList<IAgentSource> Sources => [.. AgentIds.Trackable.Select(a => new DemoSource(a))];
}

/// <summary>Gives the invented repositories. After some seconds a new worktree and a new commit without a branch appear, so that the pop-ups can be seen.</summary>
public sealed class DemoRepoReader : IRepoReader
{
    internal bool Extra;

    static BranchInfo Local(string name, string repo, double last, string? tree) => new()
    {
        Name = name, Tip = DemoData.Oid(repo + name), TipDate = DemoData.Ago(last), TipSubject = "Merge the last changes", TipAuthor = "Demo User", Merge = MergeState.Integration,
        Upstream = "origin/" + name, CreatedAt = DemoData.Ago(400), CreatedSource = DateSource.Reflog, WorktreeId = tree
    };

    DemoData.Item[] Items(DemoData.Repo r) => Extra && r.Id == "demo-commodore"
        ? [.. r.Items, new("codex/drive-light", AgentIds.Codex, 0, 0, 1, 1, "Show the drive light after a reset", Tree: "drive-light", Dirty: 2, Chat: "The drive light stays off")] : r.Items;

    static WorkingState Work(int n, double age) => new()
    {
        Modified = n - n / 3, Untracked = n / 3, Total = n, NewestChange = DemoData.Ago(age), ReadAt = DateTimeOffset.UtcNow,
        Files = [.. Enumerable.Range(0, n).Select(i => new ChangedFile(DemoData.Files[(i + n) % DemoData.Files.Length], i < n - n / 3 ? 'M' : '?', DemoData.Ago(age + i * 0.002)))]
    };

    public Task<RepoSnapshot> ReadAsync(RepoConfig repo, RepoSnapshot? previous, RefreshScope scope, IMergeCache cache, CancellationToken ct)
    {
        if (DemoData.Repos.FirstOrDefault(r => r.Id == repo.Id) is not { } r)
            return Task.FromResult(new RepoSnapshot { RepoId = repo.Id, Path = repo.Path, State = RepoState.Missing, Error = "The folder does not exist." });
        var items = Items(r);
        var home = r.Guessed ? r.Local : "main";
        var branches = new List<BranchInfo> { Local(home, r.Id, 0.6, "") };
        if (r.Local != home) branches.Add(Local(r.Local, r.Id, 0.2, null));
        // The user can select another branch for the guessed one.
        var chosen = r.Guessed ? repo.LocalBranches.Where(n => n == home || items.Any(i => i.Branch == n)).ToList() : [];
        branches.AddRange(items.Select(i => new BranchInfo
        {
            Name = i.Branch, Tip = DemoData.Oid(r.Id + i.Branch + (i.Ahead - 1)), TipDate = DemoData.Ago(i.Last), TipSubject = i.Subject, TipAuthor = "Demo User", Ahead = i.Ahead, Behind = (int)(i.Created * 3), Unpushed = i.Unpushed,
            Upstream = i.Unpushed < i.Ahead ? "origin/" + i.Branch : null, UpstreamGone = i.Merge == MergeState.MergedBySquash, RemoteCopyAt = i.Unpushed < i.Ahead ? DemoData.Ago(i.Last - 0.01) : null,
            DroppedTip = i.Dropped > 0 ? DemoData.Oid(r.Id + i.Branch + "dropped") : null, DroppedCommits = i.Dropped, Merge = chosen.Contains(i.Branch) ? MergeState.Integration : i.Merge, MergedInto = i.Merge == MergeState.NotMerged ? null : r.Local,
            Conflicts = i.Merge == MergeState.NotMerged ? i.Conflicts : null, CreatedAt = DemoData.Ago(i.Created), CreatedSource = DateSource.Reflog, WorktreeId = i.Tree
        }));
        var trees = new List<WorktreeInfo> { new() { Id = "", IsMain = true, Path = DemoData.PathOf(r), Branch = home, Head = DemoData.Oid(r.Id + home), Work = Work(r.MainDirty, 0.3) } };
        trees.AddRange(items.Where(i => i.Tree is not null).Select(i => new WorktreeInfo
        {
            Id = i.Tree!, Path = DemoData.TreePath(r, i), Branch = i.Branch, Head = DemoData.Oid(r.Id + i.Branch + (i.Ahead - 1)), Exists = !i.Missing, CreatedAt = DemoData.Ago(i.Created), CreatedSource = DateSource.WorktreeFolder,
            Missing = i.Missing ? i.Reason : WorktreeMissing.None, StatusError = i.Unread, HasSubmodules = i.Submodules,
            Work = i.Missing || i.Unread is not null ? null : Work(i.Dirty, i.DirtyAge) with { Ignored = i.Ignored ?? [], IgnoredTotal = i.Ignored?.Length ?? 0 }
        }));
        if (r.Id == "demo-tui")
            trees.Add(new() { Id = "probe", Path = @"C:\Users\demo\.codex\worktrees\7c1e\Tedd.TUI", Head = DemoData.Oid(Extra ? "detached again" : "detached"), UniqueCommits = Extra ? 3 : 2, CreatedAt = DemoData.Ago(13), CreatedSource = DateSource.WorktreeFolder, Work = Work(0, 13), CodexThreadId = "demo-codex-probe" });
        return Task.FromResult(new RepoSnapshot
        {
            RepoId = r.Id, Path = DemoData.PathOf(r), CommonDir = Path.Combine(DemoData.PathOf(r), ".git"), State = RepoState.Ok, ScannedAt = DateTimeOffset.UtcNow, RemoteStateAsOf = DemoData.Ago(0.08),
            RemoteUrl = "https://example.com/demo/" + r.Name + ".git", LocalBranches = chosen.Count > 0 ? chosen : r.Local == home ? [home] : [r.Local, "main"], LocalBranchGuessed = r.Guessed && chosen.Count == 0, Branches = branches, Worktrees = trees,
            Stashes = (r.Stashes ?? []).Select((s, i) => new StashInfo(i, DemoData.Oid(s), DemoData.Ago(23), s, "main")).ToList(),
            Hidden = r.Hidden ? [new("refs/codex/snapshots/demo", DemoData.Oid("hidden"), DemoData.Ago(27), "Snapshot before a reset", 1)] : []
        });
    }

    public Task<RepoSnapshot> ResolveMergesAsync(RepoConfig repo, RepoSnapshot snapshot, IMergeCache cache, CancellationToken ct) => Task.FromResult(snapshot);

    static CommitInfo Commit(DemoData.Repo r, DemoData.Item i, int n, string parent) =>
        new(DemoData.Oid(r.Id + i.Branch + n), [parent], DemoData.Ago(i.Last + (i.Ahead - 1 - n) * 0.05), DemoData.Ago(i.Last + (i.Ahead - 1 - n) * 0.05), "Demo User", "demo@example.com", n == i.Ahead - 1 ? i.Subject : $"Step {n + 1}: prepare \"{i.Subject.ToLowerInvariant()}\"");

    public Task<IReadOnlyList<CommitInfo>> ReadOpenCommitsAsync(RepoSnapshot snapshot, CancellationToken ct)
    {
        var r = DemoData.Repos.First(r => r.Id == snapshot.RepoId);
        var l = new List<CommitInfo>();
        foreach (var i in Items(r).Where(i => i.Merge == MergeState.NotMerged))
        {
            var on = Items(r).FirstOrDefault(x => x.Branch == i.On);
            for (int n = 0; n < i.Ahead; n++)
                l.Add(Commit(r, i, n, n > 0 ? DemoData.Oid(r.Id + i.Branch + (n - 1)) : on is not null ? DemoData.Oid(r.Id + on.Branch + (on.Ahead - 1)) : DemoData.Oid(r.Id + "main")));
        }
        return Task.FromResult<IReadOnlyList<CommitInfo>>(l);
    }

    public async Task<IReadOnlyList<CommitInfo>> ReadCommitsAsync(RepoSnapshot snapshot, string tip, int max, CancellationToken ct)
    {
        var all = (await ReadOpenCommitsAsync(snapshot, ct)).ToDictionary(c => c.Oid);
        var l = new List<CommitInfo>();
        for (var at = tip; at is not null && all.TryGetValue(at, out var c) && l.Count < max; at = c.Parents.FirstOrDefault()) l.Add(c);
        return l;
    }

    public Task<RepoIdentity> IdentifyAsync(string path, CancellationToken ct) =>
        Task.FromResult(new RepoIdentity(RepoState.NotAGitRepository, path, "", null, null, [], "Demo mode cannot add repositories."));
    public Task<IReadOnlyList<string>> FindRepositoriesAsync(string folder, int maxDepth, CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>([@"D:\Code\sample-one", @"D:\Code\sample-two"]);
    public IReadOnlyList<OrphanFolder> FindOrphans(IEnumerable<(string Root, string? Agent)> managedRoots, CancellationToken ct) =>
        [new(@"C:\Users\demo\.codex\worktrees\3f9a\Tedd.Defrag", AgentIds.Codex, @"D:\Code\Tedd.Defrag\.git\worktrees\old", DemoData.Ago(39), "The repository does not list this folder any more.")];
}

/// <summary>Reports two changes after some seconds.</summary>
public sealed class DemoMonitor(DemoRepoReader git) : IChangeMonitor
{
    readonly CancellationTokenSource _stop = new();
    int _started;
    public event Action<RepoChange>? RepoChanged;
    public event Action<AgentChange>? AgentChanged;
    public IReadOnlyList<VolumeStatus> Status => [new("D:", "Change journal", null), new("C:", "Change journal", null)];

    public Task SetTargetsAsync(MonitorTargets targets, CancellationToken ct)
    {
        if (targets.Repos.Count > 0 && Interlocked.Exchange(ref _started, 1) == 0)
            _ = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(int.TryParse(Environment.GetEnvironmentVariable("AGENTREPOS_DEMO_EVENT"), out var s) ? s : 25), _stop.Token);
                git.Extra = true;
                RepoChanged?.Invoke(new("demo-commodore", RefreshScope.Everything));
                RepoChanged?.Invoke(new("demo-tui", RefreshScope.Everything));
                AgentChanged?.Invoke(new(AgentIds.Codex, false, [], []));
            });
        return Task.CompletedTask;
    }
    public void SavePositions() { }
    public async ValueTask DisposeAsync() => await _stop.CancelAsync();
}

public sealed class DemoSource(string agent) : IAgentSource
{
    static readonly (string User, string Reply)[] Talk =
    [
        ("Please look at this and tell me what is wrong first. Do not change anything yet.", "I read the code and found the cause.\n\n1. The first call has a timeout of **2 seconds**.\n2. There is no second try.\n3. The error is hidden, so the page stays empty.\n\nI suggest a small retry policy in `RetryPolicy.cs`. Do you want me to make it?"),
        ("Yes. Use a worktree so that my checkout stays clean.", "Done. The work is on its own branch in a new worktree.\n\n```csharp\npublic sealed class RetryPolicy(int attempts, TimeSpan delay)\n{\n    public async Task<T> RunAsync<T>(Func<Task<T>> call)\n    {\n        for (int i = 1; ; i++)\n            try { return await call(); }\n            catch (TimeoutException) when (i < attempts) { await Task.Delay(delay * i); }\n    }\n}\n```\n\nAll 42 tests pass."),
        ("Good. Add a test for the case where every attempt fails.", "Added `Fails_after_the_last_attempt`. It checks the number of calls and the final exception.\n\n| Test | Result |\n|---|---|\n| First attempt works | passed |\n| Second attempt works | passed |\n| Every attempt fails | passed |\n\nThe changes are **not committed** yet.")
    ];

    public string AgentId => agent;
    public AgentProbe Probe() => new(true, @"C:\Users\demo\." + agent);
    public IReadOnlyList<AgentWatch> Watches => [];
    public IReadOnlyList<string> PolledFiles => [];
    public IReadOnlyList<LiveSession> GetLiveSessions() => agent switch
    {
        AgentIds.Claude => [new(agent, "demo-tui-claude/markdown-tables", "Tables in the Markdown viewer", @"D:\Code\Tedd.TUI\.claude\worktrees\markdown-tables", true, DateTimeOffset.Now)],
        AgentIds.Codex => [new(agent, "demo-defrag-feature/job-report", "Report after each job", DemoData.TreePath(DemoData.Repos[0], DemoData.Repos[0].Items[4]), true, DateTimeOffset.Now)],
        _ => []
    };

    public Task SyncAsync(IAgentIndex index, SyncRequest request, IProgress<SyncProgress>? progress, CancellationToken ct)
    {
        var b = new ImportBatch();
        foreach (var r in DemoData.Repos)
            foreach (var i in r.Items.Append(new("codex/drive-light", AgentIds.Codex, 0, 0, 1, 1, "Show the drive light after a reset", Tree: "drive-light", Chat: r.Id == "demo-commodore" ? "The drive light stays off" : null)))
                if (i.Agent == agent && i.Chat is not null) Add(b, r, i);
        for (int n = 0; n < 14; n++) Plain(b, DemoData.Repos[n % DemoData.Repos.Length], n);
        if (agent == AgentIds.Codex)
        {
            b.Conversations.Add(new() { SourceId = "demo-codex-probe", Title = "Why does the screen lose lines?", Folder = @"C:\Users\demo\.codex\worktrees\7c1e\Tedd.TUI", Model = "demo-large", StartedAt = DemoData.Ago(13), LastActiveAt = DemoData.Ago(12.8), Tokens = TokenCoverage.Recorded });
            b.Messages.Add(new("demo-codex-probe", "0", 0, MessageRole.User, "Find out why the screen loses lines when the window changes its size.", DemoData.Ago(13)));
            b.Worktrees.Add(new(@"C:\Users\demo\.codex\worktrees\7c1e\Tedd.TUI", null, "develop", @"D:\Code\Tedd.TUI", DemoData.Ago(13), "demo-codex-probe", "the thread list of the Codex app"));
        }
        if (agent == AgentIds.Claude)
        {
            b.Quota.Add(new("five_hour", "5 hours", 38, DemoData.Now.AddHours(2.2), false, false, DemoData.Now.AddMinutes(-9), null));
            b.Quota.Add(new("weekly", "Week", 71, DemoData.Now.AddDays(2.6), true, false, DemoData.Now.AddMinutes(-9), null));
        }
        if (agent == AgentIds.Codex) b.Quota.Add(new("weekly", "Week", 24, DemoData.Now.AddDays(4.1), false, false, DemoData.Now.AddMinutes(-2), null));
        if (agent == AgentIds.Antigravity) b.Quota.Add(new("model", "Model quota", null, DemoData.Now.AddHours(5), false, true, DemoData.Now.AddHours(-1.5), "The last request was refused."));
        index.Commit(b);
        return Task.CompletedTask;
    }

    void Add(ImportBatch b, DemoData.Repo r, DemoData.Item i)
    {
        string id = r.Id + "-" + i.Branch, repo = DemoData.PathOf(r);
        var start = DemoData.Ago(i.Created).AddMinutes(-3); var end = DemoData.Ago(Math.Min(i.Last, i.Dirty > 0 ? i.DirtyAge : i.Last));
        string? tree = i.Tree is null ? null : DemoData.TreePath(r, i);
        b.Conversations.Add(new() { SourceId = id, Title = i.Chat, Folder = repo, Model = "demo-large", Branch = "main", StartedAt = start, LastActiveAt = end, Tokens = agent == AgentIds.Cursor ? TokenCoverage.NotRecorded : TokenCoverage.Recorded, SourcePath = @"C:\Users\demo\." + agent + @"\sessions\" + r.Id });
        for (int n = 0; n < Talk.Length; n++)
        {
            b.Messages.Add(new(id, "u" + n, n * 4, MessageRole.User, n == 0 ? i.Chat + ". " + Talk[n].User : Talk[n].User, start.AddMinutes(n * 9)));
            b.Messages.Add(new(id, "t" + n, n * 4 + 1, MessageRole.Tool, n == 1 && tree is not null ? $"Shell: git worktree add -b {i.Branch} \"{tree}\"" : "Read: " + DemoData.Files[n], start.AddMinutes(n * 9 + 1)));
            b.Messages.Add(new(id, "a" + n, n * 4 + 2, MessageRole.Assistant, Talk[n].Reply, start.AddMinutes(n * 9 + 4)));
        }
        var made = DemoData.Ago(i.Created);
        b.GitActions.Add(tree is not null
            ? new(id, "1", GitVerb.WorktreeAdd, i.Branch, tree, repo, made.AddSeconds(-1), made.AddSeconds(1), true, false, true, $"git worktree add -b {i.Branch} \"{tree}\"")
            : new(id, "1", GitVerb.BranchCreate, i.Branch, null, repo, made.AddSeconds(-1), made.AddSeconds(1), true, false, true, "git switch -c " + i.Branch));
        for (int n = 0; n < i.Ahead; n++) b.Commits.Add(new(id, DemoData.Oid(r.Id + i.Branch + n)[..9], i.Branch, tree ?? repo, end));
        for (int n = 0; n < i.Dirty; n++) b.Paths.Add(new(id, (tree ?? repo) + "/" + DemoData.Files[(n + i.Dirty) % DemoData.Files.Length], PathUse.Edit, start, end, index(n)));
        if (tree is not null) b.Paths.Add(new(id, tree, PathUse.WorkingFolder, start, end, 1));
        if (agent != AgentIds.Cursor) b.Usage.Add(new(id, id, "demo-large", end, 41_000 + 900 * i.Ahead, 310_000, 8_400_000 + 420_000 * i.Ahead, 62_000 + 7_000 * i.Ahead));
        static int index(int n) => 1 + n % 4;
    }

    void Plain(ImportBatch b, DemoData.Repo r, int n)
    {
        string[] titles = ["Explain the module layout", "Why is the build slow?", "Rename the settings class", "Review the last change", "Write release notes", "Find unused packages", "Clean up the test names"];
        string id = $"plain-{n}"; var at = DemoData.Ago(1.3 + n * 3.7 + agent.Length * 0.2);
        b.Conversations.Add(new() { SourceId = id, Title = titles[(n + agent.Length) % titles.Length], Folder = DemoData.PathOf(r), Model = "demo-small", StartedAt = at, LastActiveAt = at.AddMinutes(25), Archived = n > 9, Tokens = agent == AgentIds.Cursor ? TokenCoverage.NotRecorded : TokenCoverage.Recorded });
        b.Messages.Add(new(id, "u", 0, MessageRole.User, titles[(n + agent.Length) % titles.Length] + ", please. Keep it short.", at));
        b.Messages.Add(new(id, "a", 1, MessageRole.Assistant, "Here is the short answer. The details are in the files that I list below.\n\n- `README.md`\n- `docs/architecture.md`", at.AddMinutes(2)));
        if (agent != AgentIds.Cursor) b.Usage.Add(new(id, id, "demo-small", at, 9_000, 40_000, 900_000, 6_500));
    }
}
