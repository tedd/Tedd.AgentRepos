using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using AgentRepos.Core;
using AgentRepos.Core.Git;
using AgentRepos.Core.Model;

namespace AgentRepos.Tests.Git;

/// <summary>What "no uncommitted files" means: nothing was left out without a word.</summary>
public sealed class StatusTests : IDisposable
{
    readonly TestFolder _dir = new();
    readonly MemoryCache _cache = new();
    readonly GitRepo _repo;
    public StatusTests() { _repo = new GitRepo(_dir); _repo.Commit("one", ("a.txt", "1\n")); }
    public void Dispose() => _dir.Dispose();
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    Task<RepoSnapshot> Scan(RepoSnapshot? previous = null, RefreshParts parts = RefreshParts.All, params string[] ids) =>
        GitRepo.Reader(_dir).ReadAsync(_repo.Config(), previous, new(parts, ids.Length == 0 ? null : ids.ToHashSet()), _cache, Ct);
    async Task<WorktreeInfo> Main() => (await Scan()).Main!;

    [Fact]
    public async Task A_failed_status_is_told_until_the_next_good_one()
    {
        _repo.Run("worktree", "add", "-q", "-b", "feat/x", "../wt"); _repo.Run("worktree", "add", "-q", "-b", "feat/y", "../wt2");
        var clean = await Scan();
        Assert.All(clean.Worktrees, w => Assert.True(w.KnownClean));
        var index = Path.Combine(_repo.Git, "worktrees/wt/index"); var good = File.ReadAllBytes(index);
        _repo.Write("new.txt", "1", _dir["wt"]); File.WriteAllText(index, "damaged");
        var s = await Scan(clean, RefreshParts.Status, "wt");
        void Bad(RepoSnapshot x) => Assert.Equal((true, false, false, true), (x.Worktrees[1].StatusError?.Length > 0, x.Worktrees[1].KnownClean, x.Worktrees[1].Work!.IsDirty, x.Worktrees[2].KnownClean));
        Bad(s); Bad(s = await Scan(s, RefreshParts.Refs)); Bad(s = await Scan(s, RefreshParts.Worktrees)); Bad(s = await Scan(s, RefreshParts.Status, "wt2")); Bad(await Scan(s));
        File.WriteAllBytes(index, good);
        Assert.Equal((null, true), (await Scan(s, RefreshParts.Status, "wt")).Worktrees[1] is var w ? (w.StatusError, w.Dirty) : default);
    }

    /// <summary>Denies the right to list a folder. A test for the state of such folders in git and in the app.</summary>
    static IDisposable Close(string folder)
    {
        var d = new DirectoryInfo(folder); var rule = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ListDirectory, AccessControlType.Deny);
        void Change(Action<DirectorySecurity> a) { var s = d.GetAccessControl(AccessControlSections.Access); a(s); d.SetAccessControl(s); }
        Change(s => s.AddAccessRule(rule));
        return new Reopen(() => Change(s => s.RemoveAccessRule(rule)));
    }
    sealed class Reopen(Action a) : IDisposable { public void Dispose() => a(); }

    [Theory] [InlineData("")] [InlineData("--index-version=4")] [InlineData("--split-index")]
    public async Task Folders_that_git_ignores_with_all_their_content(string index)
    {
        _repo.Commit("two", (".gitignore", "bin/\n!/tools/bin/\n/obj/\n**/__pycache__/*\n/artifacts/\n"));
        _repo.Write("lib/bin/run.cmd", "1"); _repo.Write("lib/bin/deep/run.cmd", "1"); _repo.Run("add", "-f", "lib/bin/deep/run.cmd"); _repo.Commit("three");
        if (index.Length > 0) _repo.Run("update-index", index);
        foreach (var f in (string[])["src/bin/net/x.dll", "tools/bin/run.cmd", "obj/x.json", "src/obj/x.json", "py/__pycache__/v/x.pyc", "artifacts/bin/x.dll", "lib/bin/new.cmd"]) _repo.Write(f, "1");
        var work = (await Main()).Work!;
        Assert.Equal(["src/", "tools/"], work.Files.Select(f => f.Path).Order(StringComparer.Ordinal));
        // Tracked files can be in the shared part of a split index, and the app does not read that part
        Assert.Equal(index == "--split-index" ? [] : ["artifacts", "obj", "py/__pycache__/v", "src/bin"], work.IgnoredFolders.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_folder_that_git_cannot_open_is_told()
    {
        _repo.Write("agent/result.txt", "1"); _repo.Write("other.txt", "1");
        RepoSnapshot s;
        using (Close(Path.Combine(_repo.Path, "agent"))) s = await Scan();
        Assert.Contains("agent/", s.Main!.StatusError); Assert.Contains("agent/", s.Error);
        Assert.Equal((RepoState.Ok, 1, false), (s.State, s.Main.Work!.Total, s.Main.KnownClean));
        Assert.Equal((null, 2), (await Scan(s)).Main is { } m ? (m.StatusError, m.Work!.Total) : default);
    }

    [Fact]
    public async Task Files_with_a_very_long_path_are_found()
    {
        var deep = string.Join('/', Enumerable.Repeat("a-folder-with-a-long-name-0123456789", 9));
        _repo.Write(deep + "/new.txt", "1");
        Assert.True(Path.Combine(_repo.Path, deep).Length > 300);
        Assert.Equal((null, 1), await Main() is var m ? (m.StatusError, m.Work!.Untracked) : default);
    }

    [Fact]
    public async Task Ignored_files_that_are_not_build_output()
    {
        _repo.Commit("ignore", (".gitignore", ".env\ndata/\n*.log\nnode_modules/\nbin/\nempty/\nlocal/\nartifacts/\n.claude/\n*.user\n"));
        foreach (var f in (string[])[".env", "data/results.json", "data/more.json", "x.log", "node_modules/a/index.js", "src/bin/x.txt", "artifacts/bin/x.exe", "App.csproj.user", "new/keep.txt", "new/data/r.json", ".claude/settings.local.json"]) _repo.Write(f, "1");
        Directory.CreateDirectory(Path.Combine(_repo.Path, "empty/sub"));
        _repo.Run("worktree", "add", "-q", "-b", "in", "local/wt");                                   // the folder has only another worktree
        WorktreeInfo m;
        // git must not look into ignored folders: they can have 100,000 files. If it did, it would complain about this one.
        using (Close(Path.Combine(_repo.Path, "node_modules"))) m = await Main();
        Assert.Null(m.StatusError);
        Assert.Equal([".env", "data/", "new/data/"], m.Work!.Ignored.Order(StringComparer.Ordinal));
        Assert.Equal((3, 1, "new/"), (m.Work.IgnoredTotal, m.Work.Total, m.Work.Files.Single().Path));
        for (int i = 0; i < 30; i++) _repo.Write($"n{i}/.env", "1");
        m = await Main();
        Assert.Equal((33, WorkingState.MaxIgnored), (m.Work!.IgnoredTotal, m.Work.Ignored.Count));
        // A copy of the file in the main checkout is no work
        _repo.Write(".env", "1", _dir["repo/local/wt"]); _repo.Write("n1/.env", "2", _dir["repo/local/wt"]);
        Assert.Equal(["n1/.env"], (await Scan()).Worktrees[1].Work!.Ignored);
    }

    [Theory] [InlineData("2")] [InlineData("4")]
    public async Task Changed_files_that_git_does_not_look_at(string version)
    {
        string[] files = ["conf/a.json", "conf/b.json", "conf/gone.json", "conf/same.json", "conf/ünï.json", "z.txt"];
        _repo.Commit("files", [.. files.Select(f => (f, "1"))]);
        _repo.Run("update-index", "--index-version", version);
        _repo.Run("update-index", "--skip-worktree", "conf/a.json", "conf/gone.json", "conf/same.json"); _repo.Run("update-index", "--assume-unchanged", "conf/b.json", "conf/ünï.json");
        Assert.Equal(0, (await Main()).Work!.IgnoredTotal);
        foreach (var f in (string[])["conf/a.json", "conf/b.json", "conf/ünï.json"]) _repo.Write(f, "changed");
        File.Delete(Path.Combine(_repo.Path, "conf/gone.json"));
        var w = (await Main()).Work!;
        Assert.Equal((0, 3), (w.Total, w.IgnoredTotal));                                               // git sees nothing
        Assert.Equal(["conf/a.json", "conf/b.json", "conf/ünï.json"], w.Ignored);
    }

    [Theory]
    [InlineData("src/App/bin/", true)] [InlineData("bin/readme.txt", true)] [InlineData("a/x.LOG", true)] [InlineData(".claude/settings.local.json", true)]
    [InlineData(".env", false)] [InlineData("out/", false)] [InlineData("log", false)] [InlineData("binary/", false)] [InlineData(".log", false)] [InlineData("results.json", false)]
    public void Names_of_build_output(string path, bool expected) => Assert.Equal(expected, BuildOutput.Contains(path));

    [Fact]
    public async Task Submodules_are_named_when_their_files_are_there()
    {
        var lib = new GitRepo(_dir, "lib"); lib.Commit("lib", ("l.txt", "1"));
        Assert.False((await Main()).HasSubmodules);
        _repo.Run("-c", "protocol.file.allow=always", "submodule", "--quiet", "add", lib.Path, "ext/lib"); _repo.Commit("add lib");
        _repo.Run("worktree", "add", "-q", "-b", "feat/x", "../wt");                                  // its submodule folder is empty
        var s = await Scan();
        Assert.Equal([true, false], s.Worktrees.Select(w => w.HasSubmodules));
        Assert.Equal([true, false], (await Scan(s, RefreshParts.Refs)).Worktrees.Select(w => w.HasSubmodules));
    }

    [Theory]
    [InlineData("local")] [InlineData("same line")] [InlineData("include")] [InlineData("worktree")]
    public async Task Programs_that_the_repository_names_do_not_start(string place)
    {
        var marker = _dir["ran.txt"].Replace('\\', '/');
        var section = "[filter \"a=b\"]clean = \"touch '" + marker + "'; cat\"\n\trequired = true\n";
        var config = Path.Combine(_repo.Git, "config");
        if (place == "include") { File.WriteAllText(Path.Combine(_repo.Git, "more"), section); File.AppendAllText(config, "[include]\n\tpath = more\n"); }
        else if (place == "worktree") { _repo.Run("config", "extensions.worktreeConfig", "true"); File.WriteAllText(Path.Combine(_repo.Git, "config.worktree"), section); }
        else File.AppendAllText(config, (place == "same line" ? "[core]" : "") + section);
        _dir.Write("repo/.git/info/attributes", "* filter=a=b\n");
        void Touch() => File.SetLastWriteTimeUtc(Path.Combine(_repo.Path, "a.txt"), DateTime.UtcNow.AddDays(-1));
        Touch();
        var reader = GitRepo.Reader(_dir, out var git); int configs = 0; git.Started = a => { if (a.Contains("--show-scope")) configs++; };
        for (int i = 0; i < 2; i++)
        {
            var m = (await reader.ReadAsync(_repo.Config(), null, new(RefreshParts.All), _cache, Ct)).Main!;
            Assert.Equal((null, false), (m.StatusError, m.Work!.IsDirty));
        }
        Assert.Equal(place == "include" ? 2 : 1, configs);
        _repo.Write("a.txt", "2\n");
        var s = await Scan();
        Assert.Equal((null, null, 1), (s.Error, s.Main!.StatusError, s.Main.Work!.Total));
        Assert.Contains("1 file can be in the list without a change", s.Main.Work.Remark);             // with a real filter this could be no change
        File.WriteAllText(Path.Combine(_repo.Path, "a.txt"), "1\n"); Touch();
        Assert.False(File.Exists(marker));
        _repo.Run("--no-optional-locks", "status");                                                   // proof that the test can fail
        Assert.True(File.Exists(marker));
    }

    [Fact]
    public async Task Only_a_changed_file_with_such_a_filter_gets_the_remark()
    {
        _repo.Commit("two", (".gitattributes", "*.ipynb filter=strip\n*.txt filter=other\n"), ("b.ipynb", "1\n"), ("c c.ipynb", "1\n"), ("d.ipynb", "1\n"));
        _repo.Run("config", "filter.strip.clean", "cat");
        var reader = GitRepo.Reader(_dir, out var git); int asked = 0; git.Started = a => { if (a[0] == "check-attr") asked++; };
        async Task<WorktreeInfo> Read() => (await reader.ReadAsync(_repo.Config(), null, new(RefreshParts.All), _cache, Ct)).Main!;
        Assert.True((await Read()).KnownClean);
        // A new, a deleted and a staged file: git does not need the filter to know these changes
        _repo.Write("new.ipynb", "1"); File.Delete(Path.Combine(_repo.Path, "d.ipynb"));
        Assert.Equal((null, null, 2, 0), await Read() is var m ? (m.StatusError, m.Work!.Remark, m.Work.Total, asked) : default);
        _repo.Write("a.txt", "2\n");
        Assert.Equal((null, null, 3, 1), await Read() is var n ? (n.StatusError, n.Work!.Remark, n.Work.Total, asked) : default);
        _repo.Write("b.ipynb", "2\n"); _repo.Write("c c.ipynb", "2\n");
        var both = await Read();
        Assert.Equal((null, 5), (both.StatusError, both.Work!.Total)); Assert.Contains("so 2 files can be", both.Work.Remark);
    }

    [Fact]
    public async Task Programs_that_the_repository_names_for_git_lfs_do_not_start()
    {
        try { _repo.Run("lfs", "version"); } catch (InvalidOperationException) { Assert.Skip("git-lfs is not installed."); }
        _repo.Run("lfs", "install", "--skip-repo"); _repo.Run("lfs", "track", "*.bin"); _repo.Commit("lfs", ("x.bin", "first text"));
        var marker = _dir["ran.txt"].Replace('\\', '/');
        _repo.Run("config", "lfs.extension.x.clean", "sh " + _dir.Write("clean.sh", $"touch '{marker}'\ncat\n").Replace('\\', '/')); _repo.Run("config", "lfs.extension.x.smudge", "cat"); _repo.Run("config", "lfs.extension.x.priority", "0");
        File.SetLastWriteTimeUtc(Path.Combine(_repo.Path, "x.bin"), DateTime.UtcNow.AddDays(-1));
        Assert.Contains("filter programs", (await Main()).Work!.Remark);                               // the text is not what the index has
        Assert.False(File.Exists(marker));
        _repo.Run("--no-optional-locks", "status");
        Assert.True(File.Exists(marker));                                                             // proof that the test can fail
    }

    [Theory] [InlineData(true)] [InlineData(false)]
    public async Task Large_file_storage_is_not_written(bool local)
    {
        try { _repo.Run("lfs", "version"); } catch (InvalidOperationException) { Assert.Skip("git-lfs is not installed."); }
        _repo.Run(["lfs", "install", "--skip-repo", .. local ? ["--local"] : Array.Empty<string>()]); _repo.Run("lfs", "track", "*.bin"); _repo.Commit("lfs", ("x.bin", "first text"), ("y.bin", "same text"));
        _repo.Write("x.bin", "other text"); File.SetLastWriteTimeUtc(Path.Combine(_repo.Path, "y.bin"), DateTime.UtcNow.AddDays(-1));
        List<string> List() => [.. Directory.EnumerateFileSystemEntries(Path.Combine(_repo.Git, "lfs"), "*", SearchOption.AllDirectories).Order()];
        var before = List();
        var m = await Main();
        Assert.Equal((null, "x.bin"), (m.StatusError, Assert.Single(m.Work!.Files).Path));
        Assert.Equal(before, List());
        Assert.Empty(Directory.Exists(_dir["scratch"]) ? Directory.EnumerateFileSystemEntries(_dir["scratch"]) : []);
        _repo.Run("--no-optional-locks", "status");
        Assert.NotEqual(before, List());                                                              // proof that the test can fail
    }

    [Fact]
    public async Task The_main_checkout_of_a_repository_that_is_marked_as_bare()
    {
        _repo.Run("worktree", "add", "-q", "-b", "feat/x", "../wt"); _repo.Write("a.txt", "2\n"); _repo.Write("new.txt", "1");
        _repo.Run("config", "core.bare", "true");
        Assert.Throws<InvalidOperationException>(() => _repo.Run("status"));
        var s = await Scan();
        Assert.Equal((RepoState.Ok, "main", 2, null, true), (s.State, s.Main!.Branch, s.Main.Work!.Total, s.Main.StatusError, s.Worktrees[1].KnownClean));
        Assert.Equal((PathNorm.Native(_repo.Path), RepoState.Ok), await GitRepo.Reader(_dir).IdentifyAsync(_dir["wt"], Ct) is var i ? (i.MainPath, i.State) : default);
        // Only worktrees are left: this is a real bare repository
        foreach (var f in Directory.EnumerateFiles(_repo.Path)) File.Delete(f);
        _repo.RunIn(_dir["wt"], "worktree", "add", "-q", "-b", "feat/y", Path.Combine(_repo.Path, "y"));
        Assert.Equal(["wt", "y"], (await Scan()).Worktrees.Select(w => w.Id));
    }

    [Fact]
    public async Task A_folder_that_is_gone_or_belongs_to_another_repository()
    {
        foreach (var n in (string[])["gone", "clone", "in"]) _repo.Run("worktree", "add", "-q", "-b", n, n == "in" ? "in" : "../" + n);
        var first = await Scan();
        Directory.Delete(_dir["gone"], true); Directory.Delete(_dir["clone"], true); _repo.RunIn(_dir.Path, "clone", "-q", "repo", "clone");
        File.Delete(Path.Combine(_repo.Path, "in/.git"));
        var s = await Scan(first, RefreshParts.Status);
        var w = s.Worktrees.ToDictionary(x => x.Id);
        Assert.Equal((false, WorktreeMissing.Deleted, null), (w["gone"].Exists, w["gone"].Missing, w["gone"].StatusError));
        Assert.Equal((true, false), (w["clone"].Exists, w["clone"].KnownClean)); Assert.Contains("another repository", w["clone"].StatusError);
        Assert.Equal((false, WorktreeMissing.NoGitFile), (w["in"].Exists, w["in"].Missing));
        Assert.Equal("in/", (await Scan(s)).Main!.Work!.Files.Single().Path);                          // git shows its files in the main checkout now
    }
}
