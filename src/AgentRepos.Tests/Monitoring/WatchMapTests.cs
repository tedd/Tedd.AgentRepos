using AgentRepos.Core.Git;
using AgentRepos.Core.Monitoring;

namespace AgentRepos.Tests.Monitoring;

using GitFiles = AgentRepos.Core.Monitoring.GitFiles;

public sealed class WatchMapTests
{
    static readonly RepoNode s_repo = new(new("r", "", [("", ""), ("a", "")], [("", "node_modules"), ("", "src/obj"), ("", "out"), ("a", "bin")]));
    static readonly RepoNode s_plain = new(new("p", "", [("", "")], [("", "node_modules")]));
    static readonly WatchMap s_map = new(
    [
        new(@"\r", s_repo, ""), new(@"\r\.git", s_repo, null), new(@"\r\.claude\worktrees\a", s_repo, "a"),
        new(@"\p", s_plain, ""), new(@"\p\.git", s_plain, null)
    ],
    [
        new(@"\users\me\.agent", "x", @"C:\Users\me\.agent", false), new(@"\users\me\.agent\sessions", "x", @"C:\Users\me\.agent\sessions", true),
        new(@"\r\.claude", "y", @"D:\link\.claude", true)
    ]);

    static string Kind(string folder)
    {
        var c = s_map.Classify(folder);
        return c.Hits.Length == 0 ? "-" : string.Join(',', c.Hits.Select(h => $"{h.Root.Repo.Id}:{h.Root.WorktreeId}{h.AdminId}:{h.Kind}"));
    }

    [Theory]
    [InlineData(@"\r", "r::Files")]
    [InlineData(@"\R\SRC\deep", "r::Files")]
    [InlineData(@"\r\src\obj", "-")]
    [InlineData(@"\R\SRC\OBJ\x", "-")]
    [InlineData(@"\r\src\objects", "r::Files")]
    [InlineData(@"\r\tools\obj", "r::Files")] // nobody said that git ignores this one
    [InlineData(@"\r\node_modules\x\y", "-")]
    [InlineData(@"\r\binary", "r::Files")]
    [InlineData(@"\r\out\bin\x", "-")]
    [InlineData(@"\r\out\notes", "r::Files")] // git ignores it, but it can be work
    [InlineData(@"\r\bin\x", "r::Files")]
    [InlineData(@"\r\.claude\worktrees\a\bin\x", "-")]
    [InlineData(@"\r\sub\.git", "r::Module")] // a repository in a worktree
    [InlineData(@"\r\sub\.git\refs", "r::Module")]
    [InlineData(@"\r\sub\.git\refs\remotes\origin", "r::Module")]
    [InlineData(@"\r\sub\.git\refs\codex\x", "-")]
    [InlineData(@"\r\sub\.git\objects\ab", "-")]
    [InlineData(@"\r\sub\.git\logs\refs", "-")]
    [InlineData(@"\r\node_modules\x\.git", "-")]
    [InlineData(@"\r\.claude\worktrees\a\sub\.git\refs\heads", "r:a:Module")]
    [InlineData(@"\r2\src", "-")]
    [InlineData(@"\", "-")]
    [InlineData(@"\r\.claude\worktrees\a", "r:a:Files")]
    [InlineData(@"\r\.claude\worktrees\a\src", "r:a:Files")]
    [InlineData(@"\r\.claude\worktrees\b\src", "r::Files")]
    [InlineData(@"\r\.git", "r::GitTop")]
    [InlineData(@"\r\.git\objects\ab", "-")]
    [InlineData(@"\r\.git\logs\refs\heads", "-")]
    [InlineData(@"\r\.git\logs", "-")]
    [InlineData(@"\r\.git\logs\refs", "r::Stash")]
    [InlineData(@"\r\.git\refs", "r::Stash")]
    [InlineData(@"\r\.git\refs\heads\feature\x", "r::Refs")]
    [InlineData(@"\r\.git\refs\remotes\origin", "r::Refs")]
    [InlineData(@"\r\.git\refs\tags", "r::Refs")]
    [InlineData(@"\r\.git\refs\codex\turn-diffs\1", "-")]
    [InlineData(@"\r\.git\refs\air-checkpoints", "-")]
    [InlineData(@"\r\.git\reftable", "r::RefTable")]
    [InlineData(@"\r\.git\worktrees", "r::WorktreeList")]
    [InlineData(@"\r\.git\worktrees\b", "r:b:WorktreeAdmin")]
    [InlineData(@"\r\.git\worktrees\b\logs", "-")]
    [InlineData(@"\r\.git\worktrees\b\rebase-merge", "-")]
    [InlineData(@"\r\.git\worktrees\b\reftable", "r:b:WorktreeRefTable")]
    [InlineData(@"\r\.git\modules\ext\m\refs\heads", "r::Module")]
    [InlineData(@"\r\.git\modules\ext\m", "r::Module")]
    [InlineData(@"\r\.git\modules\ext\m\modules\deep", "r::Module")]
    [InlineData(@"\r\.git\modules\ext\m\objects\ab", "-")]
    [InlineData(@"\r\.git\modules\ext\m\logs", "-")]
    [InlineData(@"\r\.git\worktrees\b\modules\ext\m\refs", "r:b:Module")]
    [InlineData(@"\r\.git\worktrees\b\modules\ext\m\objects", "-")]
    public void Folder_kinds(string folder, string expected) => Assert.Equal(expected, Kind(folder));

    [Fact]
    public void Only_folders_without_exceptions_below_pass_their_class_on()
    {
        Assert.True(s_map.Classify(@"\other\place").Inherits);
        Assert.True(s_map.Classify(@"\p\node_modules\x").Inherits);
        Assert.True(s_map.Classify(@"\p\.git\objects").Inherits);
        foreach (var folder in (string[])["", @"\users", @"\users\me", @"\p\.git\logs", @"\p\src", @"\r\.claude", @"\r\.git"]) Assert.False(s_map.Classify(folder).Inherits, folder);
        Assert.True(s_map.Classify(@"\users\me").RootsBelow);
        Assert.False(s_map.Classify(@"\users\you").RootsBelow);
        // a worktree in a noise folder
        var map = new WatchMap([new(@"\p", s_plain, ""), new(@"\p\bin\wt", s_plain, "w")], []);
        Assert.False(map.Classify(@"\p\bin").Inherits);
        Assert.Equal("w", map.Classify(@"\p\bin\wt\src").Hits.Single().Root.WorktreeId);
    }

    [Theory]
    [InlineData(@"\users\me\.agent", @"x=C:\Users\me\.agent")]
    [InlineData(@"\users\me\.agent\other", "")]
    [InlineData(@"\users\me\.agent\sessions\2026\12", @"x=C:\Users\me\.agent\sessions\2026\12")]
    [InlineData(@"\users\me", "")]
    [InlineData(@"\r\.claude\worktrees\a\src", @"y=D:\link\.claude\worktrees\a\src")] // also a worktree
    public void Agent_folders_keep_the_spelling_of_the_watch(string folder, string expected) =>
        Assert.Equal(expected, string.Join(',', s_map.Classify(folder).Agents.Select(a => a.Root.AgentId + "=" + a.Folder)));

    [Fact]
    public void A_target_can_be_the_root_of_a_volume_and_two_targets_can_share_a_folder()
    {
        var map = new WatchMap([new("", s_repo, ""), new("", s_plain, ""), new(@"\.git", s_repo, null)], []);
        Assert.Equal(["r", "p"], map.Classify(@"\src").Hits.Select(h => h.Root.Repo.Id));
        Assert.Equal(2, map.Classify(@"\").Hits.Length);
        Assert.Equal(DirKind.Refs, map.Classify(@"\.git\refs\heads").Hits.Single().Kind);
    }

    [Fact]
    public void Equal_targets_give_equal_maps()
    {
        WatchMap Map(params (string, string)[] worktrees) { var n = new RepoNode(new("r", "", worktrees, [])); return new([new(@"\r", n, ""), new(@"\r\.git", n, null)], []); }
        Assert.True(Map(("", "")).SameAs(Map(("", ""))));
        Assert.False(Map(("", "")).SameAs(Map(("", ""), ("a", "")))); // worktree "a" is on another volume, but its admin folder is here
    }

    [Theory]
    [InlineData("bin", "bin", true, true)]
    [InlineData("bin", "bin,src/obj", false, true)]
    [InlineData("bin,src/obj", "bin", false, false)] // changes in src/obj were dropped until now
    [InlineData("bin", "obj", false, false)]
    public void A_folder_that_git_does_not_ignore_any_more_must_be_read_again(string old, string now, bool same, bool reported)
    {
        static WatchMap Map(string ignored) { var n = new RepoNode(new("r", "", [("", "")], [.. ignored.Split(',').Select(f => ("", f))])); return new([new(@"\r", n, ""), new(@"\r\.git", n, null)], []); }
        Assert.Equal(same, Map(old).SameAs(Map(now)));
        Assert.Equal([reported, true], Map(now).Roots.Select(Map(old).Reported));
    }
}

public sealed class GitFilesTests : IDisposable
{
    readonly TestFolder _dir = new();
    public void Dispose() => _dir.Dispose();

    RefreshParts After(Action change)
    {
        var before = GitFiles.Stamp(_dir.Path)!;
        change();
        return GitFiles.Compare(before, GitFiles.Stamp(_dir.Path)!);
    }

    [Fact]
    public void Lock_files_and_messages_mean_nothing()
    {
        _dir.Write("HEAD", "ref: refs/heads/main");
        Assert.Equal(RefreshParts.None, After(() => { _dir.Write("index.lock", "x"); _dir.Write("COMMIT_EDITMSG", "x"); _dir.Write("ORIG_HEAD", "x"); _dir.Write("logs/HEAD", "x"); }));
        Assert.Equal(RefreshParts.None, After(() => File.Delete(_dir["index.lock"])));
    }

    [Fact]
    public void A_file_that_is_replaced_by_rename_is_a_change_also_with_the_same_size_and_time()
    {
        var time = DateTime.UtcNow.AddDays(-1);
        File.SetLastWriteTimeUtc(_dir.Write("index", "aaaa"), time);
        Assert.Equal(RefreshParts.Status, After(() => { File.SetLastWriteTimeUtc(_dir.Write("index.lock", "bbbb"), time); File.Move(_dir["index.lock"], _dir["index"], true); }));
        Assert.Equal(RefreshParts.Worktrees | RefreshParts.Refs | RefreshParts.Status, After(() => _dir.Write("HEAD", "x")));
        Assert.Equal(RefreshParts.Refs, After(() => _dir.Write("packed-refs", "x")));
        Assert.Equal(RefreshParts.Worktrees | RefreshParts.Status, After(() => Directory.CreateDirectory(_dir["rebase-merge"])));
        Assert.Equal(RefreshParts.None, After(() => _dir.Write("rebase-merge/msgnum", "1")));
        Assert.Null(GitFiles.Stamp(_dir["missing"]));
    }

    [Fact]
    public void The_listing_has_the_ids_that_the_journal_uses()
    {
        _dir.Write("sub/x", "1"); _dir.Write("file", "12345");
        foreach (var folder in (string[])[_dir.Path, Environment.SystemDirectory + @"\drivers"]) // mostly two different file systems
        {
            int compared = 0;
            var entries = new Dictionary<string, UInt128>();
            Assert.True(UsnNative.ListFolder(folder, (name, id, size, _, isFolder) => { if (name is not ("." or "..")) entries[name.ToString()] = id; if (name is "file") Assert.Equal((5, false), (size, isFolder)); }));
            foreach (var (name, id) in entries.Take(20))
            {
                using var h = UsnNative.OpenForQuery(Path.Combine(folder, name));
                if (h.IsInvalid || !UsnNative.TryGetId(h, out _, out var own)) continue;
                Assert.Equal(own, id); compared++;
            }
            Assert.True(compared >= 2);
        }
    }

    [Fact]
    public void A_long_folder_listing_is_complete()
    {
        for (int i = 0; i < 700; i++) _dir.Write("a rather long file name to fill the buffer " + i, "");
        _dir.Write("index", "x");
        int n = 0;
        Assert.True(UsnNative.ListFolder(_dir.Path, (name, _, _, _, _) => { if (name is not ("." or "..")) n++; }));
        Assert.Equal(701, n);
        Assert.Equal(RefreshParts.Status, After(() => File.Delete(_dir["index"])));
    }
}
