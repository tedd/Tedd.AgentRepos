using AgentRepos.Core.Git;
using AgentRepos.Core.Model;

namespace AgentRepos.Tests.Git;

public sealed class BranchTests : IDisposable
{
    readonly TestFolder _dir = new();
    readonly MemoryCache _cache = new();
    public void Dispose() => _dir.Dispose();
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    static readonly RefreshScope RefsOnly = new(RefreshParts.Refs);

    Task<RepoSnapshot> Read(GitRepo r, params string[] local) => GitRepo.Reader(_dir).ReadAsync(r.Config(local), null, RefreshScope.Everything, _cache, Ct);

    [Fact]
    public async Task Creation_times_names_and_empty_branches()
    {
        var r = new GitRepo(_dir); r.Commit("one", ("a.txt", "1"));
        r.Run("branch", "feat/new"); var tNew = r.Now;
        r.Run("branch", "feat/old-name"); var tOld = r.Now;
        r.Run("branch", "-m", "feat/old-name", "feat/renamed");
        r.Run("branch", "-c", "feat/renamed", "feat/copy"); var tCopy = r.Now;
        r.Run("switch", "-q", "-c", "feat/merged"); r.Commit("two", ("b.txt", "2"));
        r.Run("switch", "-q", "main"); r.Run("merge", "-q", "--no-ff", "-m", "merge", "feat/merged");
        r.Run("switch", "-q", "-c", "feat/pulled", "HEAD~1"); r.Run("merge", "-q", "--ff-only", "main"); r.Run("switch", "-q", "main");
        r.Run("branch", "feat/expired"); File.WriteAllText(Path.Combine(r.Git, "logs/refs/heads/feat/expired"), "");
        r.Run("branch", "feat/cut");
        var cut = Path.Combine(r.Git, "logs/refs/heads/feat/cut"); File.WriteAllText(cut, File.ReadAllText(cut).Replace(new string('0', 40), new string('1', 40)));
        var s = await Read(r);
        var b = s.Branches.ToDictionary(x => x.Name);

        Assert.Equal((MergeState.NoCommits, tNew, DateSource.Reflog, "main", null), (b["feat/new"].Merge, b["feat/new"].CreatedAt, b["feat/new"].CreatedSource, b["feat/new"].CreatedFrom, b["feat/new"].MergedInto));
        Assert.Equal(tOld, b["feat/renamed"].CreatedAt); Assert.Equal(["feat/old-name"], b["feat/renamed"].FormerNames);
        Assert.Equal(tCopy, b["feat/copy"].CreatedAt); Assert.Empty(b["feat/copy"].FormerNames); // the log of the original is copied too
        Assert.Equal((MergeState.Merged, "main"), (b["feat/merged"].Merge, b["feat/merged"].MergedInto));
        Assert.Equal(MergeState.NoCommits, b["feat/pulled"].Merge);        // moved, but never had a commit
        foreach (var name in (string[])["feat/expired", "feat/cut"]) Assert.Equal((null, DateSource.Unknown, MergeState.Merged), (b[name].CreatedAt, b[name].CreatedSource, b[name].Merge));
        Assert.Equal(MergeState.Integration, b["main"].Merge);
        Assert.Equal(("one", "Test Person", GitRepo.Start.AddMinutes(3)), (b["feat/new"].TipSubject, b["feat/new"].TipAuthor, b["feat/new"].TipDate));
    }

    [Fact]
    public async Task With_more_than_one_local_branch_the_nearest_one_counts()
    {
        var r = new GitRepo(_dir); r.Commit("one", ("a.txt", "1"));
        r.Run("switch", "-q", "-c", "dev"); for (int i = 0; i < 4; i++) r.Commit("dev " + i, ("dev.txt", "" + i));
        r.Run("switch", "-q", "-c", "feat/x"); r.Commit("x", ("x.txt", "1"));
        r.Run("switch", "-q", "-c", "feat/y", "main"); r.Commit("y", ("y.txt", "1"));
        r.Run("switch", "-q", "main");
        async Task<string> All(params string[] local) => string.Join("; ", (await Read(r, local)).Branches.OrderBy(b => b.Name, StringComparer.Ordinal).Select(b => $"{b.Name} {b.Ahead} {b.Behind} {b.ComparedWith}"));
        Assert.Equal("dev 4 0 main; feat/x 1 0 dev; feat/y 1 0 main; main 0 0 main", await All("main", "dev"));
        Assert.Equal("dev 0 0 dev; feat/x 1 0 dev; feat/y 1 4 dev; main 0 4 dev", await All("dev", "main")); // both lack one commit, so the first one counts
        Assert.Equal("dev 4 0 main; feat/x 5 0 main; feat/y 1 0 main; main 0 0 main", await All("main"));
    }

    [Fact]
    public async Task Commits_of_the_local_branch_that_no_remote_has()
    {
        var r = new GitRepo(_dir); r.Commit("one", ("a.txt", "1"));
        async Task<(int, DateTimeOffset?)> Main() => (await Read(r)).Branches.Single(b => b.Name == "main") is var b ? (b.Unpushed, b.MovedAt) : default;
        r.Commit("no remote", ("a.txt", "2"));
        Assert.Equal((0, null), await Main());
        r.AddOrigin();
        Assert.Equal((0, null), await Main());
        r.Run("switch", "-q", "-c", "feat/x"); r.Commit("x", ("x.txt", "1")); r.Commit("y", ("x.txt", "2")); var old = r.Now;
        for (int i = 0; i < 3; i++) r.Run("status");
        r.Run("switch", "-q", "main"); r.Run("merge", "-q", "--ff-only", "feat/x");
        Assert.Equal((2, r.Now), await Main()); Assert.True(r.Now > old); // the commits are older than the merge
        r.Run("push", "-q", "origin", "feat/x");
        Assert.Equal((0, null), await Main()); // under another name, but on the remote
        r.Commit("z", ("x.txt", "3"));
        Assert.Equal((1, r.Now.AddMinutes(-1)), await Main());
        r.Run("push", "-q");
        Assert.Equal((0, null), await Main());
    }

    [Fact]
    public async Task A_checkout_of_a_merged_remote_branch_is_merged_and_not_new()
    {
        var r = new GitRepo(_dir); r.Commit("one", ("a.txt", "1")); r.AddOrigin();
        r.Run("switch", "-q", "-c", "feat/x"); r.Commit("two", ("b.txt", "2")); r.Run("push", "-q", "origin", "feat/x");
        r.Run("switch", "-q", "main"); r.Run("branch", "-D", "feat/x"); r.Run("merge", "-q", "--no-ff", "-m", "m", "origin/feat/x");
        r.Run("branch", "feat/x", "origin/feat/x");
        var b = (await Read(r)).Branches.Single(x => x.Name == "feat/x");
        Assert.Equal((MergeState.Merged, "origin/feat/x", "origin/feat/x"), (b.Merge, b.CreatedFrom, b.Upstream));
    }

    [Fact]
    public async Task An_expired_creation_time_stays_known_from_the_last_scan()
    {
        var r = new GitRepo(_dir); r.Commit("one", ("a.txt", "1")); r.Run("branch", "feat/x"); var t = r.Now;
        var reader = GitRepo.Reader(_dir);
        var first = await reader.ReadAsync(r.Config(), null, RefreshScope.Everything, _cache, Ct);
        File.WriteAllText(Path.Combine(r.Git, "logs/refs/heads/feat/x"), "");
        var second = await reader.ReadAsync(r.Config(), first, RefsOnly, _cache, Ct);
        Assert.Equal(t, second.Branches.Single(b => b.Name == "feat/x").CreatedAt);
    }

    [Fact]
    public async Task Ahead_behind_and_unpushed_do_not_need_an_upstream()
    {
        var r = new GitRepo(_dir); r.Commit("one", ("a.txt", "1")); r.AddOrigin();
        r.Run("switch", "-q", "-c", "pushed"); r.Commit("p1", ("p.txt", "1")); r.Commit("p2", ("p.txt", "2"));
        r.Run("push", "-q", "origin", "pushed");                              // without -u
        r.Commit("p3", ("p.txt", "3"));
        r.Run("switch", "-q", "-c", "gone", "main"); r.Commit("g", ("g.txt", "1")); r.Run("push", "-q", "-u", "origin", "gone"); r.Run("push", "-q", "origin", "--delete", "gone");
        r.Run("switch", "-q", "main"); r.Commit("m2", ("m.txt", "1"));
        var s = await Read(r);
        var b = s.Branches.ToDictionary(x => x.Name);
        Assert.Equal((3, 1, 1, null, false), (b["pushed"].Ahead, b["pushed"].Behind, b["pushed"].Unpushed, b["pushed"].Upstream, b["pushed"].UpstreamGone));
        Assert.Equal((1, "origin/gone", true), (b["gone"].Unpushed, b["gone"].Upstream, b["gone"].UpstreamGone));
        Assert.Equal((0, 0, 1, "origin/main"), (b["main"].Ahead, b["main"].Behind, b["main"].Unpushed, b["main"].Upstream));
    }

    [Fact]
    public async Task A_clone_of_a_single_branch_knows_what_was_pushed()
    {
        var r = new GitRepo(_dir); r.Commit("one", ("a.txt", "1")); var origin = r.AddOrigin();
        r.RunIn(_dir.Path, "clone", "-q", "--single-branch", "file:///" + origin.Replace('\\', '/'), "single");
        var folder = _dir["single"]; var config = Path.Combine(folder, ".git", "config");
        RepoSnapshot? last = null;
        async Task<(string?, int)> Get(string name)
        {
            last = await GitRepo.Reader(_dir).ReadAsync(new RepoConfig { Id = "r2", Path = folder }, last, RefsOnly, _cache, Ct);
            var b = last.Branches.Single(x => x.Name == name);
            return (b.Upstream, b.Unpushed);
        }
        r.RunIn(folder, "switch", "-q", "-c", "feat/x"); r.CommitIn(folder, "x", ("x.txt", "1"));
        Assert.Equal((null, 1), await Get("feat/x"));
        r.RunIn(folder, "push", "-q", "-u", "origin", "feat/x");
        Assert.Equal(("origin/feat/x", 0), await Get("feat/x"));
        r.RunIn(folder, "config", "core.autocrlf", "false");
        Assert.Equal(("origin/feat/x", 0), await Get("feat/x"));
        // A later change of the file is no push
        r.CommitIn(folder, "x2", ("x.txt", "2")); r.RunIn(folder, "config", "core.autocrlf", "input");
        Assert.True(File.GetLastWriteTimeUtc(config) > r.Now.UtcDateTime);
        Assert.Equal(("origin/feat/x", 2), await Get("feat/x"));                                       // the number can be too high, but not too low
        last = null; Assert.Equal(("origin/feat/x", 2), await Get("feat/x"));
        // A new branch that was pushed since the last scan. This says nothing about the other one
        r.RunIn(folder, "switch", "-q", "-c", "feat/y", "main"); r.CommitIn(folder, "y", ("y.txt", "1")); r.RunIn(folder, "push", "-q", "-u", "origin", "feat/y");
        Assert.Equal(("origin/feat/y", 0), await Get("feat/y")); Assert.Equal(("origin/feat/x", 2), await Get("feat/x"));
        r.RunIn(folder, "fetch", "-q", "origin", "feat/x");
        Assert.Equal(("origin/feat/x", 1), await Get("feat/x"));                                       // the fetch found the first commit there
        r.RunIn(folder, "fetch", "-q", r.Path, "main");                                                // not a remote of this repository
        Assert.Equal(("origin/feat/x", 2), await Get("feat/x"));
    }

    [Fact]
    public async Task Time_of_the_copy_on_the_remote()
    {
        var r = new GitRepo(_dir); r.Commit("one", ("a.txt", "1")); r.AddOrigin();
        r.Run("switch", "-q", "-c", "pushed"); r.Commit("p1", ("p.txt", "1")); r.Run("push", "-q", "origin", "pushed"); r.Commit("p2", ("p.txt", "2")); r.Run("push", "-q", "origin", "pushed"); var t = r.Now;
        r.Run("branch", "tracks-main", "origin/main"); r.Run("push", "-q", "-u", "origin", "pushed:other-name"); r.Run("branch", "local-name", "--track", "origin/other-name"); var other = r.Now.AddMinutes(-1);
        r.Run("branch", "never");
        var b = (await Read(r)).Branches.ToDictionary(x => x.Name);
        Assert.Equal((t, other, null, null), (b["pushed"].RemoteCopyAt, b["local-name"].RemoteCopyAt, b["never"].RemoteCopyAt, b["tracks-main"].RemoteCopyAt));
        File.Delete(Path.Combine(r.Git, "logs/refs/remotes/origin/pushed"));
        Assert.Null((await Read(r)).Branches.Single(x => x.Name == "pushed").RemoteCopyAt);
    }

    [Fact]
    public async Task Without_a_remote_only_commits_outside_of_the_local_branches_count()
    {
        var r = new GitRepo(_dir); r.Commit("one", ("a.txt", "1")); r.Commit("two", ("a.txt", "2"));
        r.Run("switch", "-q", "-c", "feat/x"); r.Commit("x", ("x.txt", "1"));
        var s = await Read(r);
        Assert.Null(s.RemoteUrl); Assert.Null(s.RemoteStateAsOf);
        Assert.Equal([("feat/x", 1), ("main", 0)], s.Branches.Select(b => (b.Name, b.Unpushed)));
        // A remote that never got a push: nothing is safe
        r.Run("remote", "add", "origin", "https://host.invalid/x.git");
        Assert.Equal([("feat/x", 3), ("main", 2)], (await Read(r)).Branches.Select(b => (b.Name, b.Unpushed)));
    }

    [Fact]
    public async Task The_remote_branch_alone_is_a_local_branch_too()
    {
        var r = new GitRepo(_dir); r.Commit("one", ("a.txt", "1")); r.AddOrigin();
        r.Run("switch", "-q", "-c", "feat/x"); r.Commit("x", ("x.txt", "1"));
        // Merged on the server: origin/main has it, main does not
        r.Run("push", "-q", "origin", "feat/x:main"); r.Run("fetch", "-q");
        var b = (await Read(r)).Branches.Single(x => x.Name == "feat/x");
        Assert.Equal((MergeState.Merged, "main", 0), (b.Merge, b.MergedInto, b.Ahead));
        r.Run("branch", "-D", "main");
        Assert.Equal(["main"], (await Read(r)).LocalBranches);
    }

    [Fact]
    public async Task Names_with_other_letters_and_a_subject_with_special_characters()
    {
        var r = new GitRepo(_dir, "répo ø"); r.Commit("one", ("a.txt", "1"));
        r.Run("switch", "-q", "-c", "feat/blåbær-試験"); r.Commit("Fix \"x\" | æøå 100%", ("ordner ü/ø.txt", "1"));
        r.Write("ordner ü/ny ø.txt", "1");
        var s = await Read(r);
        var b = s.Branches.Single(x => x.Name == "feat/blåbær-試験");
        Assert.Equal(("Fix \"x\" | æøå 100%", "", GitRepo.Start.AddMinutes(5)), (b.TipSubject, b.WorktreeId, b.CreatedAt));
        Assert.Equal("ordner ü/ny ø.txt", s.Main!.Work!.Files.Single().Path);
        Assert.NotNull(s.Main.Work.NewestChange);
    }
}
