using System.Collections.Concurrent;
using AgentRepos.Core;
using AgentRepos.Core.Git;
using AgentRepos.Core.Model;
using AgentRepos.Core.Tracking;

namespace AgentRepos.Tests.Git;

/// <summary>Submodules and embedded repositories: work in them is not lost without a word.</summary>
public sealed class ModuleTests : IDisposable
{
    readonly TestFolder _dir = new();
    readonly MemoryCache _cache = new();
    readonly ConcurrentQueue<string> _calls = new();
    readonly GitRepo _lib, _repo;
    readonly RepoReader _reader;

    public ModuleTests()
    {
        _lib = new GitRepo(_dir, "lib"); _lib.Commit("lib", ("l.txt", "1\n"));
        _repo = new GitRepo(_dir); _repo.Commit("one", ("a.txt", "1\n"));
        _reader = GitRepo.Reader(_dir, out var git); git.Started = a => _calls.Enqueue(a[0]);
    }
    public void Dispose() => _dir.Dispose();
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    async Task<List<WorktreeInfo>> Read(RepoSnapshot? previous = null) { _calls.Clear(); return [.. (await _reader.ReadAsync(_repo.Config(), previous, RefreshScope.Everything, _cache, Ct)).Worktrees]; }
    async Task<WorktreeInfo> Main() => (await Read())[0];
    string AddLib(string path = "lib")
    {
        _repo.Run("-c", "protocol.file.allow=always", "submodule", "--quiet", "add", _lib.Path, path); _repo.Commit("add " + path);
        return Path.Combine(_repo.Path, path);
    }
    string AddTree(string name)
    {
        _repo.Run("worktree", "add", "-q", "-b", name, "../" + name);
        _repo.RunIn(_dir[name], "-c", "protocol.file.allow=always", "submodule", "--quiet", "update", "--init", "--recursive");
        return _dir[name];
    }
    static IEnumerable<string> Files(WorktreeInfo w) => w.Work!.Files.Select(f => f.Status + " " + f.Path);

    [Theory]
    [InlineData("2", false)] [InlineData("4", false)] [InlineData("2", true)]
    public async Task Uncommitted_files_are_found_in_each_worktree(string version, bool split)
    {
        _lib.Run("-c", "protocol.file.allow=always", "submodule", "--quiet", "add", _lib.Path, "deep"); _lib.Commit("add deep");
        var lib = AddLib("ext/lib"); _repo.RunIn(lib, "-c", "protocol.file.allow=always", "submodule", "--quiet", "update", "--init", "--recursive");
        var tree = AddTree("wt");
        foreach (var f in (string[])[_repo.Path, tree]) { _repo.RunIn(f, "update-index", "--index-version", version); if (split) _repo.RunIn(f, "update-index", "--split-index"); }
        Assert.All(await Read(), w => Assert.Equal((true, true, null, 0), (w.HasSubmodules, w.KnownClean, w.StatusError, w.ModuleWork.Count)));
        foreach (var f in (string[])[_repo.Path, tree]) { _repo.Write("ext/lib/l.txt", "2\n", f); _repo.Write("ext/lib/new.txt", "1", f); _repo.Write("ext/lib/deep/l.txt", "3\n", f); }
        _repo.Write("b.txt", "1");
        var all = await Read();
        Assert.Equal(["? b.txt", "M ext/lib/l.txt", "? ext/lib/new.txt", "M ext/lib/deep/l.txt"], Files(all[0]));
        Assert.Equal(["M ext/lib/l.txt", "? ext/lib/new.txt", "M ext/lib/deep/l.txt"], Files(all[1]));
        Assert.Equal((3, 2, 1), (all[1].Work!.Total, all[1].Work!.Modified, all[1].Work!.Untracked));
        Assert.NotNull(all[1].Work!.NewestChange);
    }

    /// <summary>The monitor needs these folders. Without them each build in a submodule starts a scan.</summary>
    [Fact]
    public async Task Ignored_folders_of_a_submodule_have_the_path_in_front()
    {
        _lib.Commit("ignore", (".gitignore", "bin/\nobj/\n"), ("tool/bin.txt", "1"));
        var lib = AddLib();
        _repo.Write("lib/tool/bin/x.dll", "1"); _repo.Write("lib/obj/x.obj", "1");
        Assert.Equal(["lib/obj", "lib/tool/bin"], (await Main()).Work!.IgnoredFolders.Order());
        Assert.True((await Main()).KnownClean);
        // A tracked file in such a folder is work, so the monitor must look there
        _repo.RunIn(lib, "add", "-f", "obj/x.obj");
        Assert.Equal(["lib/tool/bin"], (await Main()).Work!.IgnoredFolders);
    }

    [Fact]
    public async Task A_repository_that_git_add_put_into_the_index_is_one_too()
    {
        _repo.Run("worktree", "add", "-q", "-b", "agent", "../wt");
        var inner = new GitRepo(_dir, "wt/tool"); inner.Commit("inner", ("t.txt", "1"));
        _repo.CommitIn(_dir["wt"], "add all"); _repo.Run("merge", "-q", "agent");
        var w = (await Read())[1];
        Assert.Equal((true, true), (w.HasSubmodules, w.KnownClean));
        // The commit is only in the folder that a cleanup would delete
        Assert.Equal(("tool", inner.Run("rev-parse", "HEAD"), 1, 0), Assert.Single(w.ModuleWork) is var m ? (m.Path, m.Tip, m.Commits, m.Stashes) : default);
        Assert.Contains(await Todo(), i => i.Kind == TodoKind.SubmoduleUnpushed && i.Path == w.Path);
        inner.Write("t.txt", "2");
        Assert.Equal(["M tool/t.txt"], Files((await Read())[1]));
        Assert.DoesNotContain(await Todo(), i => i.Why.Contains("You can remove"));
        // The main checkout has only an empty folder
        Assert.Equal((false, true), await Main() is var home ? (home.HasSubmodules, home.KnownClean) : default);
    }

    async Task<IReadOnlyList<TodoItem>> Todo()
    {
        var s = await _reader.ReadAsync(_repo.Config(), null, RefreshScope.Everything, _cache, Ct);
        return TodoBuilder.Build([new(_repo.Config(), s, new Dictionary<string, ItemAttribution>())], [], [], [], new Dictionary<string, TodoMark>(), TimeSpan.Zero, DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task Commits_that_only_the_submodule_has_are_told_until_they_are_pushed()
    {
        AddLib(); var tree = AddTree("wt");
        foreach (var top in (string[])[_repo.Path, tree])
        {
            var lib = Path.Combine(top, "lib");
            _repo.RunIn(lib, "switch", "-q", "--detach"); var oid = _repo.CommitIn(lib, "own", ("l.txt", top + "\n")); var at = _repo.Now.AddMinutes(-1);
            _repo.CommitIn(top, "next lib"); // the pointer is committed, so the worktree is clean
            var w = (await Read()).Single(x => x.IsMain == (top == _repo.Path));
            Assert.Equal((true, new ModuleWork("lib", oid, 1, 0, at)), (w.KnownClean, Assert.Single(w.ModuleWork)));
            _repo.RunIn(lib, "push", "-q", "origin", "HEAD:refs/heads/topic-" + Path.GetFileName(top));
            Assert.Empty((await Read()).Single(x => x.Id == w.Id).ModuleWork);
            // On a branch, and a stash
            _repo.RunIn(lib, "switch", "-q", "-c", "work"); _repo.CommitIn(lib, "own 2", ("l.txt", "3\n")); _repo.CommitIn(top, "next");
            _repo.Write("lib/l.txt", "4\n", top); _repo.RunIn(lib, "stash", "-q");
            Assert.Equal((1, 1), Assert.Single((await Read()).Single(x => x.Id == w.Id).ModuleWork) is var m ? (m.Commits, m.Stashes) : default);
            _repo.RunIn(lib, "push", "-q", "origin", "work:work-" + Path.GetFileName(top)); _repo.RunIn(lib, "stash", "drop", "-q");
            Assert.Empty((await Read()).Single(x => x.Id == w.Id).ModuleWork);
        }
    }

    [Fact]
    public async Task Commits_of_others_that_no_remote_branch_has_are_no_loss()
    {
        var lib = AddLib();
        // A commit of a pull request, and then a branch of the server that was written again
        _lib.Run("switch", "-q", "--detach"); var pull = _lib.Commit("pull request", ("p.txt", "1")); _lib.Run("update-ref", "refs/pull/1/head", pull); _lib.Run("switch", "-q", "main");
        _repo.RunIn(lib, "fetch", "-q", "origin", "refs/pull/1/head"); _repo.RunIn(lib, "checkout", "-q", pull); _repo.Commit("use the pull request");
        Assert.True(await Main() is { KnownClean: true, ModuleWork.Count: 0 });
        _lib.Run("commit", "-q", "--amend", "-m", "written again"); _repo.RunIn(lib, "fetch", "-q");
        Assert.True(await Main() is { KnownClean: true, ModuleWork.Count: 0 });
        // Own work before does not change that, when it is pushed
        _repo.RunIn(lib, "switch", "-q", "-c", "work", "origin/main"); _repo.CommitIn(lib, "own", ("o.txt", "1")); _repo.RunIn(lib, "push", "-q", "origin", "work"); _repo.RunIn(lib, "checkout", "-q", pull);
        Assert.True(await Main() is { KnownClean: true, ModuleWork.Count: 0 });
        // A short history
        _repo.RunIn(_dir.Path, "clone", "-q", "--depth", "1", "file:///" + _lib.Path.Replace('\\', '/'), "repo/short"); _repo.Commit("add short");
        for (int i = 0; i < 2; i++) _lib.Commit("next", ("l.txt", $"{i}\n"));
        _repo.RunIn(Path.Combine(_repo.Path, "short"), "fetch", "-q", "--depth", "1", "origin", "+main:refs/remotes/origin/main");
        Assert.True(await Main() is { KnownClean: true, HasSubmodules: true, ModuleWork.Count: 0 });
    }

    [Fact]
    public async Task Without_the_log_the_commits_of_a_branch_still_count()
    {
        var lib = AddLib(); var logs = Path.Combine(_repo.Git, "modules/lib/logs");
        File.WriteAllText(Path.Combine(logs, "HEAD"), ""); // gc removed the old lines
        Assert.Empty((await Main()).ModuleWork);
        _repo.RunIn(lib, "switch", "-q", "-c", "work"); _repo.CommitIn(lib, "own", ("l.txt", "2\n")); _repo.Commit("next");
        File.WriteAllText(Path.Combine(logs, "HEAD"), "");
        Assert.Equal(1, Assert.Single((await Main()).ModuleWork).Commits);
    }

    [Fact]
    public async Task A_repository_without_any_remote_is_not_asked_for_a_push()
    {
        var inner = new GitRepo(_dir, "repo/tool"); inner.Commit("inner", ("t.txt", "1")); _repo.Commit("add all");
        Assert.True(await Main() is { KnownClean: true, HasSubmodules: true, ModuleWork.Count: 0 });
        _repo.AddOrigin(); // now the user has a copy on a server, and the commits of the inner repository are not in it
        Assert.Equal(("tool", 1), Assert.Single((await Main()).ModuleWork) is var m ? (m.Path, m.Commits) : default);
    }

    [Theory]
    [InlineData("untracked", ".gitmodules", 1, 1)] [InlineData("dirty", ".gitmodules", 0, 2)] [InlineData("all", ".gitmodules", 0, 2)] [InlineData("none", ".gitmodules", 2, 0)]
    [InlineData("dirty", "config", 0, 2)] [InlineData("dirty", "diff.ignoreSubmodules", 0, 2)]
    public async Task What_the_project_ignores_is_no_change_but_a_removal_deletes_it(string value, string place, int changes, int ignored)
    {
        AddLib();
        if (place == ".gitmodules") { _repo.Run("config", "--file", ".gitmodules", "submodule.lib.ignore", value); _repo.Commit("ignore"); }
        else _repo.Run("config", place == "config" ? "submodule.lib.ignore" : place, value);
        _repo.Write("lib/l.txt", "2\n"); _repo.Write("lib/new.txt", "1");
        var w = (await Main()).Work!;
        Assert.Equal((changes, ignored, changes), (w.Total, w.IgnoredTotal, w.Files.Count)); Assert.Equal(ignored, w.Ignored.Count);
        Assert.Equal(changes > 0, w.NewestChange is not null); Assert.All(w.Ignored, f => Assert.StartsWith("lib/", f));
    }

    [Fact]
    public async Task A_submodule_that_cannot_be_read_is_not_clean()
    {
        AddLib(); var tree = AddTree("wt");
        var index = Path.Combine(_repo.Git, "modules/lib/index"); var good = File.ReadAllBytes(index); File.WriteAllBytes(index, [0, .. good.Skip(1)]);
        _repo.Write("a.txt", "2\n");
        var w = await Main();
        Assert.StartsWith("The repository in lib cannot be read: ", w.StatusError); Assert.Equal((false, true, 1), (w.KnownClean, w.HasSubmodules, w.Work!.Total));
        File.WriteAllBytes(index, good);
        // A copied .git file leads to the submodule of the other checkout, whose files are not these
        File.Delete(Path.Combine(tree, "lib/.git")); File.WriteAllText(Path.Combine(tree, "lib/.git"), "gitdir: " + Path.Combine(_repo.Git, "modules/lib").Replace('\\', '/')); _repo.Write("lib/new.txt", "1", tree);
        w = (await Read())[1];
        Assert.Equal(("The repository in lib cannot be read: Its .git file belongs to another folder.", false), (w.StatusError, w.KnownClean));
        // The same failure again is no new fact
        var s = await _reader.ReadAsync(_repo.Config(), null, RefreshScope.Everything, _cache, Ct);
        Assert.Equal(s.Worktrees[1].Work!.ReadAt, (await Read(s))[1].Work!.ReadAt);
    }

    [Fact]
    public async Task Another_worktree_or_a_link_in_the_index_is_no_submodule()
    {
        _repo.Run("worktree", "add", "-q", "-b", "agent", ".claude/worktrees/x"); _repo.Commit("add all");
        Assert.Contains(".claude/worktrees/x", _repo.Run("ls-files"));
        _repo.Write(".claude/worktrees/x/new.txt", "1");
        var all = await Read();
        Assert.Equal((false, 0), (all[0].HasSubmodules, all[0].Work!.Total)); Assert.Equal(["? new.txt"], Files(all[1]));

        AddLib(); Directory.Move(Path.Combine(_repo.Path, "lib"), _dir["moved"]); await _dir.JunctionAsync("repo/lib", _dir["moved"]);
        File.WriteAllText(_dir["moved/new.txt"], "1");
        Assert.False((await Main()).HasSubmodules);
    }

    [Fact]
    public async Task One_process_for_each_submodule_and_none_for_a_repository_without_them()
    {
        var first = await _reader.ReadAsync(_repo.Config(), null, RefreshScope.Everything, _cache, Ct);
        async Task<string> Status() { _calls.Clear(); await _reader.ReadAsync(_repo.Config(), first, new(RefreshParts.Status), _cache, Ct); return string.Join(' ', _calls); }
        Assert.Equal("status", await Status());
        var lib = AddLib(); first = await _reader.ReadAsync(_repo.Config(), null, RefreshScope.Everything, _cache, Ct);
        Assert.Equal("status status", await Status());
        _repo.CommitIn(lib, "own", ("l.txt", "2\n"));
        Assert.Equal("status status rev-list", await Status());
        Assert.Equal("status status", await Status()); // no ref moved
    }

    [Theory]
    [InlineData("filter")] [InlineData("fsmonitor")]
    public async Task Programs_that_a_submodule_names_do_not_start(string kind)
    {
        var lib = AddLib(); var marker = _dir["ran.txt"].Replace('\\', '/');
        if (kind == "fsmonitor") { _repo.Write("run.sh", "#!/bin/sh\ntouch '" + marker + "'\n", _dir.Path); _repo.RunIn(lib, "config", "core.fsmonitor", _dir["run.sh"].Replace('\\', '/')); }
        else { _repo.RunIn(lib, "config", "filter.x.clean", $"touch '{marker}'; cat"); File.WriteAllText(Path.Combine(_repo.Git, "modules/lib/info/attributes"), "*.txt filter=x\n"); }
        File.Delete(marker); _repo.Write("lib/l.txt", "2\n");
        Assert.Equal(1, (await Main()).Work!.Total);
        Assert.False(File.Exists(marker));
        _repo.Run("status"); Assert.True(File.Exists(marker)); // proof that the test can fail
    }
}
