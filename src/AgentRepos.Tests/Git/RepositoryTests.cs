using AgentRepos.Core;
using AgentRepos.Core.Git;
using AgentRepos.Core.Model;

namespace AgentRepos.Tests.Git;

public sealed class RepositoryTests : IDisposable
{
    readonly TestFolder _dir = new();
    readonly MemoryCache _cache = new();
    public void Dispose() => _dir.Dispose();
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    static readonly RefreshScope RefsOnly = new(RefreshParts.Refs);

    Task<RepoSnapshot> Read(GitRepo r, params string[] local) => GitRepo.Reader(_dir).ReadAsync(r.Config(local), null, RefreshScope.Everything, _cache, Ct);

    [Fact]
    public async Task States_of_folders_that_are_not_readable()
    {
        var reader = GitRepo.Reader(_dir);
        async Task<RepoState> State(string path) => (await reader.ReadAsync(new() { Id = "x", Path = path }, null, RefreshScope.Everything, _cache, Ct)).State;
        Directory.CreateDirectory(_dir["plain"]); Directory.CreateDirectory(_dir["broken/.git"]);
        Assert.Equal(RepoState.Missing, await State(_dir["gone"]));
        Assert.Equal(RepoState.NotAGitRepository, await State(_dir["plain"]));
        Assert.Equal(RepoState.NotAGitRepository, await State(_dir["broken"]));
        Assert.Equal(RepoState.NotAGitRepository, await State("not/absolute"));
        Assert.Equal(RepoState.Missing, (await reader.IdentifyAsync(_dir["gone"], Ct)).State);
        // The test folder can be inside of a clone. Then the answer is the clone, but never this folder.
        var broken = await reader.IdentifyAsync(_dir["broken"], Ct);
        Assert.True(broken.State == RepoState.NotAGitRepository || PathNorm.Key(broken.MainPath) != PathNorm.Key(_dir["broken"]));
    }

    [Fact]
    public async Task A_folder_inside_of_a_repository_is_not_a_repository_for_a_scan()
    {
        var r = new GitRepo(_dir); r.Commit("one", ("sub/a.txt", "1"));
        var s = await GitRepo.Reader(_dir).ReadAsync(new() { Id = "x", Path = Path.Combine(r.Path, "sub") }, null, RefreshScope.Everything, _cache, Ct);
        Assert.Equal(RepoState.NotAGitRepository, s.State);
    }

    [Fact]
    public async Task A_new_repository_without_commits()
    {
        var r = new GitRepo(_dir);
        r.Write("a.txt", "1");
        var s = await Read(r);
        Assert.Equal((RepoState.Ok, 0, 0), (s.State, s.Branches.Count, s.LocalBranches.Count));
        Assert.Equal(("main", "", 1), (s.Main!.Branch, s.Main.Head, s.Main.Work!.Untracked));
        Assert.Equal(RepoState.Ok, (await GitRepo.Reader(_dir).IdentifyAsync(r.Path, Ct)).State);
    }

    [Fact]
    public async Task Identify_from_a_subfolder_a_worktree_and_a_junction()
    {
        var r = new GitRepo(_dir, "real/repo"); r.Commit("one", ("sub/a.txt", "1"));
        r.Run("branch", "feat/x");
        r.Run("worktree", "add", "-q", "../../wt", "feat/x");
        r.AddOrigin();
        await _dir.JunctionAsync("link", _dir["real"]);
        var reader = GitRepo.Reader(_dir);
        var ids = new List<RepoIdentity>();
        foreach (var p in (string[])[r.Path, Path.Combine(r.Path, "sub"), _dir["wt"], _dir["link/repo"], r.Path.Replace('\\', '/') + "/"]) ids.Add(await reader.IdentifyAsync(p, Ct));
        Assert.All(ids, i => Assert.Equal((RepoState.Ok, PathNorm.Native(r.Path), PathNorm.Native(r.Git), "main"), (i.State, i.MainPath, i.CommonDir, i.DefaultBranch)));
        Assert.Equal(["feat/x", "main"], ids[0].Branches);
        Assert.Equal(_dir["origin.git"], ids[0].RemoteUrl);
        // A scan through the junction gives the same key
        var s = await reader.ReadAsync(new() { Id = "x", Path = _dir["link/repo"] }, null, RefreshScope.Everything, _cache, Ct);
        Assert.Equal(PathNorm.Native(r.Git), s.CommonDir);
    }

    [Theory]
    [InlineData("https://user:secret@host.invalid/a/b.git", "https://host.invalid/a/b.git")]
    [InlineData("https://ghp_secret@host.invalid/a/b", "https://host.invalid/a/b")]
    [InlineData("https://host.invalid/a/b@c", "https://host.invalid/a/b@c")]
    [InlineData("ssh://git:secret@host.invalid:22/a", "ssh://git@host.invalid:22/a")]
    [InlineData("git@host.invalid:a/b.git", "git@host.invalid:a/b.git")]
    [InlineData("D:\\x\\origin.git", "D:\\x\\origin.git")]
    public void Remote_addresses_lose_their_secrets(string url, string expected) => Assert.Equal(expected, GitFiles.WithoutSecrets(url));

    [Fact]
    public void Configuration_with_quotes_comments_and_continued_lines()
    {
        _dir.Write("config", "[core]\n\tbare = false ; no\n[remote \"up \\\"x\\\"\"]\n\turl = \"D:\\\\a b\\\\c\"  # text\n[Remote \"origin\"] url = https://t@host.invalid/a\\\nb\n\tpruneTags\n[include]\n\tpath = x\n");
        var c = GitFiles.ReadConfig(_dir.Path, out var includes);
        Assert.True(includes);
        Assert.Equal([("core", null, "bare", "false"), ("remote", "up \"x\"", "url", "D:\\a b\\c"), ("remote", "origin", "url", "https://t@host.invalid/ab"), ("remote", "origin", "prunetags", "true"), ("include", null, "path", "x")], c);
        Assert.Equal("https://host.invalid/ab", GitFiles.RemoteUrl(_dir.Path, out _));
    }

    [Fact]
    public async Task Automatic_local_branch()
    {
        var r = new GitRepo(_dir); r.Commit("one", ("a.txt", "1"));
        r.Run("branch", "-m", "main", "trunk");
        Assert.Equal(["trunk"], (await Read(r)).LocalBranches);          // the main checkout
        r.Run("branch", "master");
        Assert.Equal(["master"], (await Read(r)).LocalBranches);
        r.Run("update-ref", "refs/remotes/origin/prod", "HEAD");
        r.Run("symbolic-ref", "refs/remotes/origin/HEAD", "refs/remotes/origin/prod");
        Assert.Equal(["prod"], (await Read(r)).LocalBranches);           // the default branch of origin, also when it is only there
        r.Run("branch", "main");
        Assert.Equal(["main"], (await Read(r)).LocalBranches);
        Assert.Equal(["trunk", "prod"], (await Read(r, "trunk", "missing", "prod")).LocalBranches);
        Assert.Equal(["main"], (await Read(r, "missing")).LocalBranches);
    }

    [Fact]
    public async Task Time_of_the_last_fetch()
    {
        var r = new GitRepo(_dir); r.Commit("one", ("a.txt", "1")); var origin = r.AddOrigin();
        Assert.Null((await Read(r)).RemoteStateAsOf);
        var clone = new GitRepo(_dir, "clone", create: false);
        clone.RunIn(_dir.Path, "clone", "-q", origin, "clone"); var t = clone.Now;
        Assert.Equal(t, (await Read(clone)).RemoteStateAsOf);                 // a clone writes no FETCH_HEAD
        clone.Run("fetch", "-q");
        Assert.InRange((await Read(clone)).RemoteStateAsOf!.Value, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddMinutes(1));

        // A fetch that fails empties the file and gives it a new time
        var head = Path.Combine(clone.Git, "FETCH_HEAD"); var fetched = new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero); File.SetLastWriteTimeUtc(head, fetched.UtcDateTime);
        var good = await Read(clone);
        Assert.Equal(fetched, good.RemoteStateAsOf);
        clone.Run("remote", "set-url", "origin", _dir["nothing"]); Assert.Throws<InvalidOperationException>(() => clone.Run("fetch", "-q"));
        Assert.Equal(0, new FileInfo(head).Length);
        Assert.Equal(t, (await Read(clone)).RemoteStateAsOf);
        Assert.Equal(fetched, (await GitRepo.Reader(_dir).ReadAsync(clone.Config(), good, RefsOnly, _cache, Ct)).RemoteStateAsOf);
    }

    [Fact]
    public async Task The_automatic_local_branch_does_not_follow_the_main_checkout()
    {
        var r = new GitRepo(_dir); r.Commit("one", ("a.txt", "1")); r.Run("branch", "-m", "main", "trunk");
        r.Run("switch", "-q", "-c", "feat/rewrite"); r.Commit("x", ("x.txt", "1"));
        static string Local(RepoSnapshot s) => string.Join(',', s.LocalBranches) + (s.LocalBranchGuessed ? "?" : "");
        var s = await Read(r);
        Assert.Equal("trunk", Local(s));
        Assert.Equal((MergeState.Checking, 1), s.Branches.Single(b => b.Name == "feat/rewrite") is var b ? (b.Merge, b.Ahead) : default);

        // No usual name: only a guess, and it stays the same
        r.Run("branch", "-m", "trunk", "live"); r.Run("switch", "-q", "live");
        var guess = await Read(r);
        Assert.Equal("live?", Local(guess));
        r.Run("switch", "-q", "feat/rewrite");
        var reader = GitRepo.Reader(_dir);
        var next = await reader.ReadAsync(r.Config(), guess, RefreshScope.Everything, _cache, Ct);
        Assert.Equal("live?", Local(next));
        next = await reader.ReadAsync(r.Config("live"), next, RefsOnly, _cache, Ct);
        Assert.Equal("live", Local(next));               // the user confirmed it
        r.Run("branch", "-m", "live", "other");
        next = await reader.ReadAsync(r.Config(), next, RefsOnly, _cache, Ct);
        Assert.Equal("feat/rewrite?", Local(next));
        r.Run("branch", "develop");
        Assert.Equal("feat/rewrite?", Local(await reader.ReadAsync(r.Config(), next, RefsOnly, _cache, Ct)));
        r.Run("branch", "main");
        Assert.Equal("main", Local(await reader.ReadAsync(r.Config(), next, RefsOnly, _cache, Ct)));
    }

    [Fact]
    public async Task An_error_keeps_the_last_data()
    {
        var r = new GitRepo(_dir); r.Commit("one", ("a.txt", "1"));
        var first = await Read(r);
        var bad = new RepoReader(_dir["scratch"], new GitRunner(null));
        var s = await bad.ReadAsync(r.Config(), first, RefsOnly, _cache, Ct);
        Assert.Equal((RepoState.Error, 1), (s.State, s.Branches.Count));
    }

    [Fact]
    public async Task Another_owner_gives_the_facts_from_the_files()
    {
        var r = new GitRepo(_dir); r.Commit("one", ("a.txt", "1")); r.AddOrigin();
        r.Run("branch", "feat/new"); var t = r.Now;
        r.Run("switch", "-q", "-c", "feat/x"); r.Commit("x", ("x.txt", "1")); r.Run("switch", "-q", "main");
        r.Run("pack-refs", "--all"); r.Run("worktree", "add", "-q", "-b", "feat/loose", "../wt");
        var reader = GitRepo.Reader(_dir, out _, ("GIT_TEST_ASSUME_DIFFERENT_OWNER", "1"));
        var s = await reader.ReadAsync(r.Config(), null, RefreshScope.Everything, _cache, Ct);
        Assert.Equal(RepoState.DubiousOwnership, s.State);
        Assert.Contains("another Windows account", s.Error);
        Assert.Equal([("feat/loose", MergeState.NoCommits), ("feat/new", MergeState.NoCommits), ("feat/x", MergeState.Checking), ("main", MergeState.Integration)], s.Branches.Select(b => (b.Name, b.Merge)));
        Assert.Equal((t, r.Run("rev-parse", "feat/new")), (s.Branches[1].CreatedAt, s.Branches[1].Tip));
        Assert.Equal((2, "wt", null), (s.Worktrees.Count, s.Branches[0].WorktreeId, s.Worktrees[1].Work));
        Assert.Equal(["main"], s.LocalBranches);
        Assert.Same(s, await reader.ResolveMergesAsync(r.Config(), s, _cache, Ct));
        Assert.Empty(await reader.ReadOpenCommitsAsync(s, Ct));
        var id = await reader.IdentifyAsync(r.Path, Ct);
        Assert.Equal((RepoState.DubiousOwnership, 4, "main"), (id.State, id.Branches.Count, id.DefaultBranch));
        Assert.DoesNotContain("safe", File.ReadAllText(GitRepo.Environment(_dir)["GIT_CONFIG_GLOBAL"]));
    }

    [Fact]
    public async Task The_reftable_format()
    {
        var r = new GitRepo(_dir, format: "reftable"); r.Commit("one", ("a.txt", "1")); r.AddOrigin();
        r.Run("worktree", "add", "-q", "-b", "feat/x", "../wt"); var t = r.Now;
        var tip = r.CommitIn(_dir["wt"], "x", ("x.txt", "1"));
        r.Run("worktree", "add", "-q", "--detach", "../det"); var lost = r.CommitIn(_dir["det"], "lost", ("l.txt", "1"));
        r.Run("branch", "feat/old"); r.Run("branch", "-m", "feat/old", "feat/new");
        r.Write("a.txt", "2"); r.Run("stash", "-q");
        var s = await Read(r);
        Assert.Equal(RepoState.Ok, s.State);
        Assert.Equal([("", "main", true), ("det", null, true), ("wt", "feat/x", true)], s.Worktrees.Select(w => (w.Id, w.Branch, w.Exists)));
        Assert.Equal((lost, 1), (s.Worktrees[1].Head, s.Worktrees[1].UniqueCommits));
        var b = s.Branches.ToDictionary(x => x.Name);
        Assert.Equal((tip, t, "wt"), (b["feat/x"].Tip, b["feat/x"].CreatedAt, b["feat/x"].WorktreeId));
        Assert.Equal(MergeState.NoCommits, b["feat/new"].Merge); Assert.Equal(["feat/old"], b["feat/new"].FormerNames);
        Assert.Equal("main", Assert.Single(s.Stashes).Branch);
    }

    [Fact]
    public async Task A_stash_that_git_cannot_read_is_not_the_answer_none()
    {
        var r = new GitRepo(_dir, format: "reftable"); r.Commit("one", ("a.txt", "1"));
        var s = await Read(r);
        Assert.Equal((RepoState.Ok, null, 0), (s.State, s.Error, s.Stashes.Count));
        r.Write("a.txt", "2"); r.Run("stash", "-q");
        s = await Read(r);
        var oid = Assert.Single(s.Stashes).Oid;
        var file = Path.Combine(r.Git, "objects", oid[..2], oid[2..]); File.SetAttributes(file, FileAttributes.Normal); File.Delete(file);
        var after = await GitRepo.Reader(_dir).ReadAsync(r.Config(), s, RefreshScope.Everything, new MemoryCache(), Ct);
        Assert.Equal((RepoState.Ok, 1, 1), (after.State, after.Stashes.Count, after.Branches.Count));
        Assert.StartsWith("The stashes cannot be read: ", after.Error);
    }
}
