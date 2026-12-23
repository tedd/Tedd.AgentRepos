using AgentRepos.Core;
using AgentRepos.Core.Git;
using AgentRepos.Core.Model;
using AgentRepos.Core.Monitoring;

namespace AgentRepos.Tests.Git;

public sealed class FolderTests : IDisposable
{
    readonly TestFolder _dir = new();
    public void Dispose() => _dir.Dispose();
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Repositories_below_a_folder()
    {
        var a = new GitRepo(_dir, "src/a"); a.Commit("one", ("a.txt", "1"));
        a.Run("worktree", "add", "-q", "-b", "x", "../a-worktree");
        _ = new GitRepo(_dir, "src/a/inside"); _ = new GitRepo(_dir, "src/node_modules/pkg"); _ = new GitRepo(_dir, "src/group/b"); _ = new GitRepo(_dir, "src/1/2/3/deep");
        a.RunIn(_dir["src"], "init", "-q", "--bare", "bare.git");
        Directory.CreateDirectory(_dir["src/separate"]); a.RunIn(_dir["src/separate"], "init", "-q", "--separate-git-dir", _dir["git-folder"]);
        Directory.CreateDirectory(_dir["src/broken/.git"]); _ = new GitRepo(_dir, "src/broken/c");
        _ = new GitRepo(_dir, "elsewhere/d"); await _dir.JunctionAsync("src/link", _dir["elsewhere"]);
        var reader = GitRepo.Reader(_dir);
        string[] Rel(IEnumerable<string> l) => l.Select(p => Path.GetRelativePath(_dir["src"], p).Replace('\\', '/')).ToArray();
        Assert.Equal(["a", "broken/c", "group/b", "separate"], Rel(await reader.FindRepositoriesAsync(_dir["src"], 3, Ct)));
        Assert.Equal(["1/2/3/deep", "a", "broken/c", "group/b", "separate"], Rel(await reader.FindRepositoriesAsync(_dir["src"], 4, Ct)));
        Assert.Equal(["a", "separate"], Rel(await reader.FindRepositoriesAsync(_dir["src"], 1, Ct)));
        Assert.Equal([PathNorm.Native(a.Path)], await reader.FindRepositoriesAsync(a.Path, 3, Ct));
        Assert.Empty(await reader.FindRepositoriesAsync(_dir["nothing"], 3, Ct));
    }

    [Fact]
    public async Task Folders_that_their_repository_does_not_know()
    {
        var r = new GitRepo(_dir); r.Commit("one", ("a.txt", "1"));
        void Add(string path) => r.Run("worktree", "add", "-q", "--detach", _dir[path]);
        Add("root/id1/app"); Add("root/id2/pruned"); Add("root/id3/moved"); Add("root/good");
        var gone = new GitRepo(_dir, "gone"); gone.Commit("one", ("a.txt", "1")); gone.Run("worktree", "add", "-q", "--detach", _dir["root/id4/no-repo"]);
        // Forget the entry, keep the folder
        Move("root/id2/pruned", "aside"); r.Run("worktree", "prune"); Move("aside", "root/id2/pruned");
        CopyFolder("root/id1/app", "root/id1/copy");
        Move("root/id3/moved", "root/id3/new-name");
        foreach (var f in Directory.EnumerateFiles(_dir["gone"], "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
        Directory.Delete(_dir["gone"], true);
        // Not known, because the app does not look there
        _dir.Write("root/id7/.git", "gitdir: //server.invalid/share/repo/.git/worktrees/x"); _dir.Write("root/id8/.git", "gitdir: /home/person/repo/.git/worktrees/x");
        _dir.Write("root/id5/.codex-worktree-name", ""); _dir.Write("root/id6/x/.git", "no text of git"); _dir.Write("root/1/2/3/4/.git", "gitdir: D:/nothing/.git/worktrees/x");
        _ = new GitRepo(_dir, "root/repo"); _dir.Write("root/repo/sub/.git", "gitdir: D:/nothing/.git/worktrees/x");
        var time = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc); File.SetLastWriteTimeUtc(_dir["root/id2/pruned/a.txt"], time);

        var list = GitRepo.Reader(_dir).FindOrphans([(_dir["root"], "codex"), (_dir["root/id1"], "other"), (_dir["not-there"], null)], Ct).OrderBy(o => o.Path, StringComparer.Ordinal).ToList();
        Assert.Equal(["id1/copy", "id2/pruned", "id3/new-name", "id4/no-repo", "id6/x"], list.Select(o => Path.GetRelativePath(_dir["root"], o.Path).Replace('\\', '/')));
        Assert.All(list, o => Assert.Equal("codex", o.Agent));
        Assert.Contains("not this folder", list[0].Reason); Assert.Contains("does not list", list[1].Reason); Assert.Contains("not this folder", list[2].Reason);
        Assert.Contains("does not exist any more", list[3].Reason); Assert.Contains("damaged", list[4].Reason);
        Assert.Equal((new DateTimeOffset(time), PathNorm.Native(Path.Combine(r.Git, "worktrees/pruned")), null), (list[1].LastWrite!.Value, list[1].GitDirTarget, list[4].GitDirTarget));
    }

    [Fact]
    public async Task Build_folders_with_tracked_files()
    {
        var r = new GitRepo(_dir); r.Commit("one", ("tools/Bin/run.cmd", "1"), ("obj.txt", "1"), ("venv/x", "1"));
        r.Write("obj/new.txt", "1");
        var reader = GitRepo.Reader(_dir);
        Assert.Equal(["bin", "venv"], await reader.FindTrackedNoiseAsync(r.Path, NoiseFolders.Default, Ct));
        Assert.Empty(await reader.FindTrackedNoiseAsync(r.Path, ["obj"], Ct));
        Assert.Empty(await reader.FindTrackedNoiseAsync(_dir["nothing"], ["obj"], Ct));
    }

    void Move(string from, string to) => Directory.Move(_dir[from], _dir[to]);

    void CopyFolder(string from, string to)
    {
        Directory.CreateDirectory(_dir[to]);
        foreach (var f in Directory.EnumerateFiles(_dir[from])) File.Copy(f, Path.Combine(_dir[to], Path.GetFileName(f)));
    }
}

public sealed class ReadOnlyTests : IDisposable
{
    readonly TestFolder _dir = new();
    public void Dispose() => _dir.Dispose();
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Folders too: a temporary file changes the time of its folder.</summary>
    static List<string> List(params string[] roots) => roots.SelectMany(root => new DirectoryInfo(root).EnumerateFileSystemInfos("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }).Append(new DirectoryInfo(root)))
        .Select(e =>
        {
            e.Refresh(); // the list of a folder can have an old time for its subfolders
            return $"{e.FullName}|{(e as FileInfo)?.Length}|{e.LastWriteTimeUtc.Ticks}|{e.CreationTimeUtc.Ticks}|{e.Attributes}";
        }).Order(StringComparer.Ordinal).ToList();

    [Theory] [InlineData("files")] [InlineData("reftable")]
    public async Task Nothing_in_a_repository_changes(string format)
    {
        var r = new GitRepo(_dir, format: format);
        r.Commit("one", ("a.txt", "1\n2\n3\n4\n5\n"), ("b.txt", "1\n"), ("bin/x.txt", "1\n")); r.AddOrigin();
        foreach (var n in (string[])["squash", "open", "conflict"]) { r.Run("switch", "-q", "-c", n, "main"); r.Commit(n + "1", (n == "conflict" ? "a.txt" : n + ".txt", n)); r.Commit(n + "2", (n + "2.txt", n)); }
        r.Run("switch", "-q", "main"); r.Run("merge", "-q", "--squash", "squash"); r.Commit("squash", ("a.txt", "0\n"));
        r.Run("worktree", "add", "-q", "-b", "wt", "../wt"); r.Run("worktree", "add", "-q", "--detach", "../det"); r.CommitIn(_dir["det"], "d", ("d.txt", "1"));
        r.CommitIn(_dir["wt"], "lost", ("lost.txt", "1")); r.RunIn(_dir["wt"], "reset", "-q", "--hard", "main");
        r.Write("b.txt", "2\n"); r.Run("stash", "-q"); r.Write("b.txt", "3\n"); r.Write("new/n.txt", "1");
        // The index has other times now. A plain "git status" would write the index.
        foreach (var f in (string[])[Path.Combine(r.Path, "a.txt"), _dir["wt/a.txt"]]) File.SetLastWriteTimeUtc(f, DateTime.UtcNow.AddSeconds(-30));

        // Windows can finish the changes of the commands above some time later (a file that a virus scanner still reads is deleted when it is closed)
        var before = List(r.Path, _dir["wt"], _dir["det"], _dir["origin.git"]); int waits = 0;
        for (int calm = 0; calm < 3 && waits < 20; waits++)
        {
            await Task.Delay(2500, Ct);
            var next = List(r.Path, _dir["wt"], _dir["det"], _dir["origin.git"]);
            calm = next.SequenceEqual(before) ? calm + 1 : 0;
            before = next;
        }
        TestContext.Current.SendDiagnosticMessage($"{format}: stable after {waits} looks");
        var reader = GitRepo.Reader(_dir, out var git); var calls = new System.Collections.Concurrent.ConcurrentQueue<string>(); git.Started = a => calls.Enqueue(a[0]);
        var cache = new MemoryCache(); var config = r.Config();
        await reader.IdentifyAsync(_dir["wt"], Ct);
        var s = await reader.ReadAsync(config, null, RefreshScope.Everything, cache, Ct);
        s = await reader.ResolveMergesAsync(config, s, cache, Ct);
        s = await reader.ReadAsync(config, s, RefreshScope.Everything, cache, Ct);
        Assert.Equal([MergeState.NotMerged, MergeState.NotMerged, MergeState.MergedBySquash], new[] { "conflict", "open", "squash" }.Select(n => s.Branches.Single(b => b.Name == n).Merge));
        Assert.Equal(1, s.Branches.Single(b => b.Name == "wt").DroppedCommits);
        await reader.ReadOpenCommitsAsync(s, Ct); await reader.ReadCommitsAsync(s, s.Branches[0].Tip, 10, Ct);
        await reader.FindRepositoriesAsync(_dir.Path, 3, Ct); await reader.FindTrackedNoiseAsync(r.Path, NoiseFolders.Default, Ct); reader.FindOrphans([(_dir.Path, null)], Ct);
        Assert.Contains("merge-tree", calls); Assert.Contains("status", calls);
        var after = List(r.Path, _dir["wt"], _dir["det"], _dir["origin.git"]);
        var changes = string.Join("\n", before.Except(after).Select(e => "before " + e).Concat(after.Except(before).Select(e => "after " + e)).Select(e => e.Replace(_dir.Path, "")));
        Assert.True(changes.Length == 0, changes);

        // Proof that the test can fail
        r.Run("status");
        Assert.NotEqual(before, List(r.Path, _dir["wt"], _dir["det"], _dir["origin.git"]));
    }
}
