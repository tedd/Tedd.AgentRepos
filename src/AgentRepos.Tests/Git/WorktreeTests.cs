using AgentRepos.Core;
using AgentRepos.Core.Git;
using AgentRepos.Core.Model;

namespace AgentRepos.Tests.Git;

public sealed class WorktreeTests : IDisposable
{
    readonly TestFolder _dir = new();
    readonly MemoryCache _cache = new();
    readonly GitRepo _repo;
    public WorktreeTests() { _repo = new GitRepo(_dir); _repo.Commit("one", ("a.txt", "1\n"), ("b.txt", "1\n"), ("c.txt", "1\n"), ("old name.txt", "a long text that stays the same\n")); }
    public void Dispose() => _dir.Dispose();
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    async Task<Dictionary<string, WorktreeInfo>> Read(RepoSnapshot? previous = null) => (await Scan(previous)).Worktrees.ToDictionary(w => w.Id);
    Task<RepoSnapshot> Scan(RepoSnapshot? previous = null) => GitRepo.Reader(_dir).ReadAsync(_repo.Config(), previous, RefreshScope.Everything, _cache, Ct);

    [Fact]
    public async Task Paths_ids_and_missing_folders()
    {
        _repo.Run("worktree", "add", "-q", "-b", "feat/x", "../one/app"); var t = _repo.Now;
        _repo.Run("worktree", "add", "-q", "-b", "feat/y", "../two/app");
        _repo.Run("worktree", "add", "-q", "-b", "feat/z", "../gone");
        Directory.Delete(_dir["gone"], true);
        _repo.Run("worktree", "lock", "--reason", "in use by agent", "../one/app"); _repo.Run("worktree", "lock", "../two/app");
        _repo.Run("worktree", "move", "-f", "-f", "../two/app", "../moved");
        var s = await Scan(); var w = s.Worktrees.ToDictionary(x => x.Id);
        Assert.Equal(["", "app", "app1", "gone"], s.Worktrees.Select(x => x.Id));
        Assert.True(s.Worktrees[0].IsMain);
        Assert.Equal((PathNorm.Native(_dir["one/app"]), "feat/x", true, true, "in use by agent"), (w["app"].Path, w["app"].Branch, w["app"].Exists, w["app"].Locked, w["app"].LockReason));
        Assert.Equal((PathNorm.Native(_dir["moved"]), true, null), (w["app1"].Path, w["app1"].Locked, w["app1"].LockReason));
        Assert.Equal((false, null, false, "feat/z"), (w["gone"].Exists, w["gone"].Work, w["gone"].Detached, w["gone"].Branch));
        Assert.Equal((t, DateSource.Reflog), (w["app"].CreatedAt, w["app"].CreatedSource));
        Assert.Equal("app", s.Branches.Single(b => b.Name == "feat/x").WorktreeId);
        Assert.Null(s.Error);
    }

    [Fact]
    public async Task A_folder_without_its_git_file_is_missing()
    {
        _repo.Run("worktree", "add", "-q", "-b", "feat/x", "wt"); // inside of the main checkout: git would answer for that one
        File.Delete(Path.Combine(_repo.Path, "wt/.git"));
        Assert.Equal((false, null), (await Read())["wt"] is var w ? (w.Exists, w.Work) : default);
    }

    [Fact]
    public async Task Detached_heads_with_commits_that_nothing_else_has()
    {
        _repo.Run("worktree", "add", "-q", "--detach", "../clean");
        _repo.Run("worktree", "add", "-q", "--detach", "../lost");
        _repo.CommitIn(_dir["lost"], "l1", ("l.txt", "1")); var tip = _repo.CommitIn(_dir["lost"], "l2", ("l.txt", "2"));
        var w = await Read();
        Assert.Equal((true, 0), (w["clean"].Detached, w["clean"].UniqueCommits));
        Assert.Equal((null, tip, 2), (w["lost"].Branch, w["lost"].Head, w["lost"].UniqueCommits));
        _repo.Run("tag", "keep", tip + "~1");
        Assert.Equal(1, (await Read())["lost"].UniqueCommits);
        _repo.Run("branch", "keep-too", tip);
        Assert.Equal(0, (await Read())["lost"].UniqueCommits);
        _repo.Run("branch", "-D", "keep-too"); _repo.Run("tag", "-a", "-m", "release", "v1", tip); _repo.Run("tag", "-a", "-m", "again", "v1-signed", "v1");
        Assert.Equal(0, (await Read())["lost"].UniqueCommits);                                      // an annotated tag has an id of its own
    }

    [Fact]
    public async Task Operations_in_progress()
    {
        foreach (var n in (string[])["merge", "rebase", "pick", "revert", "bisect"]) { _repo.Run("worktree", "add", "-q", "-b", "wt-" + n, "../" + n); _repo.CommitIn(_dir[n], n, ("a.txt", n + "\n")); }
        _repo.Commit("two", ("a.txt", "2\n"));
        void Fails(string n, params string[] args) => Assert.Throws<InvalidOperationException>(() => _repo.RunIn(_dir[n], args));
        Fails("merge", "merge", "main"); Fails("rebase", "rebase", "main"); Fails("pick", "cherry-pick", "main");
        _repo.CommitIn(_dir["revert"], "again", ("a.txt", "again\n")); Fails("revert", "revert", "--no-edit", "HEAD~1");
        _repo.RunIn(_dir["bisect"], "bisect", "start");
        var w = await Read();
        Assert.Equal([GitOperation.Bisect, GitOperation.Merge, GitOperation.CherryPick, GitOperation.Rebase, GitOperation.Revert], new[] { "bisect", "merge", "pick", "rebase", "revert" }.Select(n => w[n].Operation));
        Assert.Equal(GitOperation.None, w[""].Operation);
        Assert.Equal((1, 'U'), (w["merge"].Work!.Conflicted, w["merge"].Work!.Files.Single().Status));
    }

    [Fact]
    public async Task Marks_of_the_agents()
    {
        foreach (var n in (string[])["codex", "claude", "damaged"]) _repo.Run("worktree", "add", "-q", "-b", n, "../" + n);
        File.WriteAllText(Path.Combine(_repo.Git, "worktrees/codex/codex-thread.json"), """{"version":1,"ownerThreadId":"0000-thread"}""");
        File.WriteAllText(Path.Combine(_repo.Git, "worktrees/damaged/codex-thread.json"), """{"version":1,"owner""");
        File.WriteAllText(Path.Combine(_repo.Git, "worktrees/claude/claude-desktop-worktree"), "");
        Directory.CreateDirectory(Path.Combine(_repo.Git, "worktrees/half-created"));
        var w = await Read();
        Assert.Equal(("0000-thread", false), (w["codex"].CodexThreadId, w["codex"].ClaudeDesktopMark));
        Assert.Equal((null, true), (w["claude"].CodexThreadId, w["claude"].ClaudeDesktopMark));
        Assert.Null(w["damaged"].CodexThreadId);
        Assert.False(w.ContainsKey("half-created"));
    }

    [Fact]
    public async Task Uncommitted_work()
    {
        _repo.Write("a.txt", "2\n"); _repo.Run("add", "a.txt"); _repo.Write("a.txt", "3\n");   // staged and changed again
        File.Delete(Path.Combine(_repo.Path, "b.txt"));
        _repo.Write("c.txt", "2\n");
        _repo.Run("mv", "old name.txt", "new name.txt");
        _repo.Write("added.txt", "1"); _repo.Run("add", "added.txt");
        _repo.Write("folder/deep/x.txt", "1"); _repo.Write("1 .D strange.txt", "1");
        var newest = new DateTime(2030, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(Path.Combine(_repo.Path, "folder/deep/x.txt"), newest);
        _repo.Write("folder/bin/out.dll", "1"); File.SetLastWriteTimeUtc(Path.Combine(_repo.Path, "folder/bin/out.dll"), newest.AddYears(1)); // build output is not work
        var work = (await Read())[""].Work!;
        Assert.Equal([("1 .D strange.txt", '?'), ("a.txt", 'M'), ("added.txt", 'A'), ("b.txt", 'D'), ("c.txt", 'M'), ("folder/", '?'), ("new name.txt", 'R')],
            work.Files.Select(f => (f.Path, f.Status)).OrderBy(f => f.Path, StringComparer.Ordinal));
        Assert.Equal((3, 2, 1, 2, 0, 7), (work.Staged, work.Modified, work.Deleted, work.Untracked, work.Conflicted, work.Total));
        Assert.Equal(new DateTimeOffset(newest), work.NewestChange);
        Assert.Null(work.Files.Single(f => f.Status == 'D').WrittenAt);
    }

    [Fact]
    public void A_rename_has_its_old_path_in_the_next_field()
    {
        var z = new string('0', 40);
        var s = RepoReader.ParseStatus($"2 R. N... 100644 100644 100644 {z} {z} R100 new\0? old\01 .D N... 100644 100644 000000 {z} {z} gone\0u UU N... 1 1 1 1 {z} {z} {z} both sides.txt\0# x\0garbage\01 M\0", "D:\\nothing");
        Assert.Equal([("new", 'R'), ("gone", 'D'), ("both sides.txt", 'U')], s.Files.Select(f => (f.Path, f.Status)));
        Assert.Equal((3, 0, null), (s.Total, s.Untracked, s.NewestChange));
    }

    [Fact]
    public async Task Only_the_first_files_are_listed_but_all_are_counted()
    {
        for (int i = 0; i < 230; i++) _repo.Write($"n{i:000}.txt", "1");
        var last = new DateTime(2031, 1, 1, 0, 0, 0, DateTimeKind.Utc); File.SetLastWriteTimeUtc(Path.Combine(_repo.Path, "n229.txt"), last);
        var w = (await Read())[""].Work!;
        Assert.Equal((230, 230, WorkingState.MaxFiles, new DateTimeOffset(last)), (w.Total, w.Untracked, w.Files.Count, w.NewestChange!.Value));
    }

    [Fact]
    public async Task A_worktree_inside_of_another_one_is_not_untracked_work()
    {
        _repo.Run("worktree", "add", "-q", "-b", "in", ".claude/worktrees/In-1");
        Assert.False((await Read())[""].Dirty);
        var notes = _repo.Write(".claude/notes.txt", "1");
        File.SetLastWriteTimeUtc(Path.Combine(_repo.Path, ".claude/worktrees/In-1/a.txt"), DateTime.UtcNow.AddDays(9));
        var w = await Read();
        var f = Assert.Single(w[""].Work!.Files);
        Assert.Equal((".claude/", '?', new DateTimeOffset(File.GetLastWriteTimeUtc(notes))), (f.Path, f.Status, f.WrittenAt));
        Assert.False(w["In-1"].Dirty);
    }

    [Fact]
    public async Task A_status_does_not_touch_the_shared_part_of_a_split_index()
    {
        _repo.Run("worktree", "add", "-q", "-b", "in", "in side/w t");                                  // an argument with spaces
        _repo.Run("update-index", "--split-index"); _repo.Write("new.txt", "1");
        var shared = Directory.GetFiles(_repo.Git, "sharedindex.*").Single(); var time = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc); File.SetLastWriteTimeUtc(shared, time);
        var w = await Read();
        Assert.Equal(["new.txt"], w[""].Work!.Files.Select(f => f.Path));
        Assert.Equal(time, File.GetLastWriteTimeUtc(shared));

        var reader = GitRepo.Reader(_dir, out var git); git.CanProtect = _ => false;
        var s = await reader.ReadAsync(_repo.Config("main"), null, RefreshScope.Everything, new MemoryCache(), TestContext.Current.CancellationToken);
        Assert.Null(s.Worktrees.Single(t => t.IsMain).Work); Assert.Contains("split index", s.Error);
        Assert.Equal(time, File.GetLastWriteTimeUtc(shared));
    }

    [Fact]
    public async Task Changes_in_a_submodule_are_changes_of_the_worktree()
    {
        var lib = new GitRepo(_dir, "lib"); lib.Commit("lib", ("l.txt", "1"));
        _repo.Run("-c", "protocol.file.allow=always", "submodule", "--quiet", "add", lib.Path, "lib"); _repo.Commit("add lib");
        _repo.Write("lib/l.txt", "2"); _repo.Write("lib/new.txt", "2");
        Assert.Equal([("lib/l.txt", 'M'), ("lib/new.txt", '?')], (await Read())[""].Work!.Files.Select(f => (f.Path, f.Status)));
        _repo.CommitIn(Path.Combine(_repo.Path, "lib"), "changed");
        Assert.Equal([("lib", 'M')], (await Read())[""].Work!.Files.Select(f => (f.Path, f.Status)));  // another commit is a change of this repository
        // The submodule itself is a repository with its own main checkout
        var id = await GitRepo.Reader(_dir).IdentifyAsync(Path.Combine(_repo.Path, "lib"), Ct);
        Assert.Equal((RepoState.Ok, PathNorm.Native(Path.Combine(_repo.Path, "lib")), PathNorm.Native(Path.Combine(_repo.Git, "modules/lib"))), (id.State, id.MainPath, id.CommonDir));
    }

    [Fact]
    public async Task A_new_worktree_with_the_same_id_is_not_the_old_one()
    {
        _repo.Run("worktree", "add", "-q", "-b", "feat/x", "../wt"); _repo.Write("n.txt", "1", _dir["wt"]);
        var first = await Scan();
        Assert.True(first.Worktrees[1].Dirty);
        _repo.Run("worktree", "remove", "--force", "../wt"); _repo.Run("worktree", "add", "-q", "-b", "feat/y", "../wt");
        var second = await GitRepo.Reader(_dir).ReadAsync(_repo.Config(), first, new(RefreshParts.Worktrees), _cache, Ct);
        Assert.Equal(("wt", "feat/y", null), (second.Worktrees[1].Id, second.Worktrees[1].Branch, second.Worktrees[1].Work));
        Assert.Equal("wt", second.Branches.Single(b => b.Name == "feat/y").WorktreeId);              // the new branch came with it
        Assert.Null(second.Branches.Single(b => b.Name == "feat/x").WorktreeId);
        Assert.NotNull(second.Worktrees[0].Work);
    }

    /// <summary>The app saves milliseconds and remembers dates that git forgets. Both must not look like a new worktree.</summary>
    [Fact]
    public async Task Uncommitted_work_stays_known_when_the_creation_time_differs_a_little()
    {
        _repo.RunIn(_dir.Path, "clone", "-q", "--bare", "repo", "bare.git"); _repo.RunIn(_dir["bare.git"], "worktree", "add", "-q", "-b", "feat/b", "../wt-bare"); // no reflog there
        _repo.Run("worktree", "add", "-q", "-b", "feat/x", "../wt"); _repo.Write("n.txt", "1", _dir["wt"]); _repo.Write("n.txt", "1", _dir["wt-bare"]);
        var reader = GitRepo.Reader(_dir); var bare = new RepoConfig { Id = "b", Path = _dir["bare.git"] };
        static DateTimeOffset Saved(DateTimeOffset t) => DateTimeOffset.FromUnixTimeMilliseconds(t.ToUnixTimeMilliseconds());
        var first = await reader.ReadAsync(bare, null, RefreshScope.Everything, _cache, Ct);
        first = first with { Worktrees = [.. first.Worktrees.Select(w => w with { CreatedAt = Saved(w.CreatedAt!.Value) })] };
        var again = await reader.ReadAsync(bare, first, new(RefreshParts.Refs), _cache, Ct);
        Assert.Same(first.Worktrees[0].Work, again.Worktrees[0].Work); Assert.True(again.Worktrees[0].Dirty);

        var scan = await Scan();
        _repo.Run("reflog", "expire", "--expire=now", "--all");
        foreach (var parts in (RefreshParts[])[RefreshParts.Refs, RefreshParts.Worktrees, RefreshParts.Stashes])
        {
            var next = await reader.ReadAsync(_repo.Config(), scan, new(parts), _cache, Ct);
            Assert.Equal([false, true], next.Worktrees.Select(w => w.Work!.IsDirty));
        }
        Assert.Equal(DateSource.WorktreeFolder, (await reader.ReadAsync(_repo.Config(), scan, new(RefreshParts.Worktrees), _cache, Ct)).Worktrees[1].CreatedSource);
    }

    [Fact]
    public async Task Reasons_for_a_missing_folder()
    {
        foreach (var n in (string[])["deleted", "no-file", "left-over", "usb", "server", "wsl", "home", "release"]) _repo.Run("worktree", "add", "-q", "-b", n, "../" + n);
        Directory.Delete(_dir["deleted"], true); File.Delete(_dir["no-file/.git"]);
        File.Delete(_dir["release/.git"]);                                                            // a name of build output, but the user gave it to a worktree
        foreach (var f in Directory.EnumerateFiles(_dir["left-over"])) File.Delete(f);
        _dir.Write("left-over/bin/x.dll", "1");
        void Admin(string id, string path) => File.WriteAllText(Path.Combine(_repo.Git, "worktrees", id, "gitdir"), path + "\n");
        var free = Enumerable.Range('F', 'Z' - 'F').Select(c => (char)c + ":").First(d => !DriveInfo.GetDrives().Any(x => x.Name.StartsWith(d, StringComparison.OrdinalIgnoreCase)));
        Admin("usb", free + "/work/usb/.git"); Admin("server", "//server.invalid/share/x/.git"); Admin("home", "/home/person/x/.git");
        // Made by git in WSL: the drives of Windows are below /mnt
        string Linux(string p) => "/mnt/" + char.ToLowerInvariant(p[0]) + p[2..].Replace('\\', '/');
        Admin("wsl", Linux(_dir["wsl/.git"])); File.Delete(_dir["wsl/.git"]); File.WriteAllText(_dir["wsl/.git"], "gitdir: " + Linux(Path.Combine(_repo.Git, "worktrees/wsl")) + "\n"); _dir.Write("wsl/new.txt", "1");
        var s = await Scan(); var w = s.Worktrees.ToDictionary(x => x.Id);
        Assert.Equal((WorktreeMissing.Deleted, WorktreeMissing.NoGitFile, WorktreeMissing.Deleted), (w["deleted"].Missing, w["no-file"].Missing, w["left-over"].Missing));
        Assert.Equal(WorktreeMissing.NoGitFile, w["release"].Missing);
        Assert.Equal((WorktreeMissing.NotReachable, WorktreeMissing.NetworkPath, WorktreeMissing.NotReachable), (w["usb"].Missing, w["server"].Missing, w["home"].Missing));
        Assert.All(w.Values, x => Assert.Equal(x.Exists, x.Missing == WorktreeMissing.None));
        Assert.Equal((true, null, 1, PathNorm.Native(_dir["wsl"])), (w["wsl"].Exists, w["wsl"].StatusError, w["wsl"].Work!.Total, w["wsl"].Path));
        Assert.Null(s.Error);
    }

    [Theory]
    [InlineData(@"\\server\share\x", @"D:\repo", true)] [InlineData(@"\\server\share\x", @"\\SERVER\other\repo", false)] [InlineData(@"\\server\share\x", @"\\server2\share\repo", true)]
    [InlineData(@"D:\x", @"\\server\share\repo", false)] [InlineData(@"\\wsl.localhost\Linux\home", @"D:\repo", true)]
    public void Paths_on_another_computer(string path, string home, bool elsewhere) => Assert.Equal(elsewhere, GitFiles.IsElsewhere(path, home));

    [Fact]
    public async Task Creation_time_from_the_admin_folder()
    {
        _repo.Run("worktree", "add", "-q", "-b", "feat/x", "../wt"); _repo.Run("worktree", "add", "-q", "-b", "feat/y", "../wt2");
        var admin = Path.Combine(_repo.Git, "worktrees/wt");
        foreach (var f in (string[])[Path.Combine(admin, "logs/HEAD"), Path.Combine(_repo.Git, "logs/refs/heads/feat/x")]) File.WriteAllText(f, "");
        var created = new DateTime(2026, 3, 4, 5, 6, 7, DateTimeKind.Utc); Directory.SetCreationTimeUtc(admin, created);
        // This branch has older lines, so it is older than its worktree
        var cut = Path.Combine(_repo.Git, "logs/refs/heads/feat/y"); File.WriteAllText(cut, File.ReadAllText(cut).Replace(new string('0', 40), new string('1', 40)).Replace(" 17", " 16"));
        var s = await Scan();
        Assert.Equal((new DateTimeOffset(created), DateSource.WorktreeFolder), (s.Worktrees[1].CreatedAt, s.Worktrees[1].CreatedSource));
        var b = s.Branches.ToDictionary(x => x.Name);
        Assert.Equal((new DateTimeOffset(created), DateSource.WorktreeFolder), (b["feat/x"].CreatedAt, b["feat/x"].CreatedSource));
        Assert.Equal((null, DateSource.Unknown), (b["feat/y"].CreatedAt, b["feat/y"].CreatedSource));
    }

    [Fact]
    public async Task A_status_that_fails_keeps_the_old_state_and_tells_the_reason()
    {
        _repo.Run("worktree", "add", "-q", "-b", "feat/x", "../wt"); _repo.Write("n.txt", "1", _dir["wt"]);
        var first = await Scan();
        File.WriteAllText(Path.Combine(_repo.Git, "worktrees/wt/index"), "damaged");
        var second = await Scan(first);
        Assert.Equal(RepoState.Ok, second.State);
        Assert.Contains("wt", second.Error);
        Assert.Same(first.Worktrees[1].Work, second.Worktrees[1].Work);
        Assert.Null((await Scan(second with { Worktrees = [] })).Worktrees[1].Work);
    }

    [Fact]
    public async Task A_bare_repository_has_no_main_checkout()
    {
        _repo.RunIn(_dir.Path, "clone", "-q", "--bare", "repo", "bare.git"); _repo.RunIn(_dir["bare.git"], "worktree", "add", "-q", "-b", "feat/x", "../wt");
        var reader = GitRepo.Reader(_dir);
        var id = await reader.IdentifyAsync(_dir["wt"], Ct);
        Assert.Equal((RepoState.Ok, PathNorm.Native(_dir["bare.git"])), (id.State, id.MainPath));
        var s = await reader.ReadAsync(new() { Id = "b", Path = id.MainPath }, null, RefreshScope.Everything, _cache, Ct);
        Assert.Equal((RepoState.Ok, 2, null), (s.State, s.Branches.Count, s.Main));
        Assert.Equal((PathNorm.Native(_dir["wt"]), false), (s.Worktrees.Single().Path, s.Worktrees.Single().Dirty));
    }
}
