using System.Collections.Concurrent;
using AgentRepos.Core.Git;
using AgentRepos.Core.Model;

namespace AgentRepos.Tests.Git;

/// <summary>One repository with one branch per way to merge.</summary>
public sealed class MergeMatrix : IDisposable
{
    public TestFolder Dir { get; } = new();
    public GitRepo Repo { get; }
    /// <summary>Name of a branch to the commit in main that has its work.</summary>
    public Dictionary<string, string> Merges { get; } = [];
    public RepoSnapshot Result { get; }
    public MemoryCache Cache { get; } = new();

    static string Lines(params (int Line, string Text)[] changes) =>
        string.Concat(Enumerable.Range(1, 30).Select(i => (changes.FirstOrDefault(c => c.Line == i).Text ?? "line " + i) + "\n"));

    public MergeMatrix()
    {
        var r = Repo = new GitRepo(Dir);
        r.Commit("base", [.. "abcdefghijklmnopqrstv".Select(c => ($"{c}.txt", Lines()))]);
        void Branch(string name, params (string File, string Text)[][] commits)
        {
            r.Run("switch", "-q", "-c", name, "main~0");
            int n = 0; foreach (var c in commits) r.Commit($"{name} {++n}", c);
            r.Run("switch", "-q", "main");
        }
        void Squash(string name) { r.Run("merge", "-q", "--squash", name); Merges[name] = r.Commit("squash " + name); }

        Branch("true-merge", [("a.txt", Lines((1, "A")))]);
        Branch("squash-one", [("c.txt", Lines((1, "C")))]);
        Branch("squash-many", [("d.txt", Lines((1, "D")))], [("d.txt", Lines((1, "D"), (9, "D2")))], [("d2.txt", "new")]);
        Branch("rebase", [("e.txt", Lines((1, "E")))], [("e.txt", Lines((1, "E"), (9, "E2")))]);
        Branch("squash-moved", [("f.txt", Lines((1, "F")))], [("f.txt", Lines((1, "F"), (9, "F2")))]);
        Branch("partial-pick", [("g.txt", Lines((1, "G")))], [("g.txt", Lines((1, "G"), (9, "G2")))]);
        Branch("conflict", [("h.txt", Lines((1, "H")))]);
        Branch("unmerged", [("k.txt", Lines((1, "K")))]);
        Branch("squash-reverted", [("l.txt", Lines((1, "L")))], [("l.txt", Lines((1, "L"), (9, "L2")))]);
        Branch("squash-edited", [("m.txt", Lines((1, "M")))], [("m.txt", Lines((1, "M"), (9, "M2")))]);
        Branch("net-empty", [("n.txt", Lines((1, "N")))], [("n.txt", Lines())]);
        Branch("in-develop", [("o.txt", Lines((1, "O")))]);
        Branch("squash-after-main", [("p.txt", Lines((1, "P")))]);
        Branch("rebase-lost-merge", [("q.txt", Lines((1, "Q")))]);
        Branch("spaces", [("r.txt", Lines((1, "save()")))]);
        Branch("rolled-back", [("s.txt", Lines((1, "S")))]);
        Branch("squash-then-main", [("t.txt", Lines((1, "T")))], [("t.txt", Lines((1, "T"), (9, "T2")))]);
        Branch("undone-then-main", [("v.txt", Lines((1, "V")))], [("v.txt", Lines())]);

        r.Run("merge", "-q", "--no-ff", "-m", "m", "true-merge");
        r.Run("switch", "-q", "-c", "fast-forward"); r.Commit("ff", ("b.txt", Lines((1, "B")))); r.Run("switch", "-q", "main"); r.Run("merge", "-q", "--ff-only", "fast-forward");
        r.Run("branch", "new-behind");
        Squash("squash-one"); Squash("squash-many");
        r.Run("cherry-pick", "rebase~1", "rebase");
        Squash("squash-moved"); r.Commit("later", ("f.txt", Lines((1, "F changed"), (9, "F2"))));
        r.Run("cherry-pick", "partial-pick~1");
        r.Commit("other", ("h.txt", Lines((1, "other"))));
        Squash("squash-reverted"); r.Run("revert", "--no-edit", "HEAD");
        r.Run("merge", "-q", "--squash", "squash-edited"); r.Commit("edited", ("m.txt", Lines((1, "M edited"), (9, "M2"))));
        r.Run("switch", "-q", "squash-after-main"); r.Run("merge", "-q", "--no-edit", "main"); r.Commit("p2", ("p.txt", Lines((1, "P"), (9, "P2")))); r.Run("switch", "-q", "main"); Squash("squash-after-main");
        // A rebase leaves out merge commits, and this one has work of its own
        r.Run("cherry-pick", "rebase-lost-merge");
        r.Run("switch", "-q", "rebase-lost-merge"); r.Run("merge", "-q", "--no-ff", "--no-commit", "main~1"); r.Commit("merge main, fix the build", ("important.txt", "1")); r.Run("switch", "-q", "main");
        // Only the white space changed after the pick
        r.Run("cherry-pick", "spaces");
        r.Run("switch", "-q", "spaces"); r.Write("r.txt", Lines((1, "    save()"))); r.Run("commit", "-q", "-a", "--amend", "--no-edit"); r.Run("switch", "-q", "main");
        // The branch takes back what main has from it. The result equals the commit of main before the merge
        r.Commit("s20", ("s.txt", Lines((20, "S20")))); r.Run("merge", "-q", "--no-ff", "-m", "m", "rolled-back");
        r.Run("switch", "-q", "rolled-back"); r.Commit("wrong rule", ("s.txt", Lines())); r.Run("switch", "-q", "main");
        // main comes into the branch after the squash merge, so that there is no difference any more
        Squash("squash-then-main");
        foreach (var n in (string[])["squash-then-main", "undone-then-main"]) { r.Run("switch", "-q", n); r.Run("merge", "-q", "--no-edit", "main"); r.Run("switch", "-q", "main"); }
        r.Run("switch", "-q", "-c", "empty-commit"); r.Commit("start the build"); r.Run("switch", "-q", "main");
        // The branch undoes the last commit, so that it equals an older commit of main
        r.Commit("i1", ("i.txt", Lines((1, "I")))); r.Commit("i2", ("i.txt", Lines((1, "I"), (2, "I2"))));
        r.Run("switch", "-q", "-c", "undo-last"); r.Run("revert", "--no-edit", "HEAD"); r.Run("switch", "-q", "main");
        r.Commit("i3", ("i.txt", Lines((1, "I"), (2, "I2"), (20, "I3"))));
        r.Run("switch", "-q", "-c", "develop", "main~1"); r.Run("merge", "-q", "--squash", "in-develop"); r.Commit("dev"); r.Run("switch", "-q", "main");
        r.Run("switch", "-q", "--orphan", "unrelated"); r.Commit("root", ("u.txt", "u")); r.Run("switch", "-q", "main");
        r.Run("branch", "new-at-tip");

        var reader = GitRepo.Reader(Dir);
        var first = reader.ReadAsync(r.Config("main"), null, RefreshScope.Everything, Cache, default).GetAwaiter().GetResult();
        Checking = first.Branches.Where(b => b.Merge == MergeState.Checking).Select(b => b.Name).ToHashSet();
        Result = reader.ResolveMergesAsync(r.Config("main"), first, Cache, default).GetAwaiter().GetResult();
    }

    public HashSet<string> Checking { get; }
    public void Dispose() => Dir.Dispose();
}

public sealed class MergeTests(MergeMatrix matrix) : IClassFixture<MergeMatrix>
{
    /// <summary>"cherry" is the comparison of single commits.</summary>
    internal static string Step(IReadOnlyList<string> args) => args.Contains("--cherry-mark") ? "cherry" : args[0];
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("main", MergeState.Integration)]
    [InlineData("true-merge", MergeState.Merged)]
    [InlineData("fast-forward", MergeState.Merged)]
    [InlineData("new-at-tip", MergeState.NoCommits)]
    [InlineData("new-behind", MergeState.NoCommits)]
    [InlineData("squash-one", MergeState.MergedByRebase)]
    [InlineData("rebase", MergeState.MergedByRebase)]
    [InlineData("squash-many", MergeState.MergedBySquash)]
    [InlineData("squash-then-main", MergeState.MergedBySquash)]
    [InlineData("empty-commit", MergeState.MergedBySquash)]
    [InlineData("squash-after-main", MergeState.MergedBySquash)]
    [InlineData("squash-moved", MergeState.MergedEarlier)]
    [InlineData("squash-reverted", MergeState.MergedEarlier)]
    [InlineData("partial-pick", MergeState.NotMerged, false)]
    [InlineData("conflict", MergeState.NotMerged, true)]
    [InlineData("squash-edited", MergeState.NotMerged, true)]
    [InlineData("net-empty", MergeState.NotMerged, false)]
    [InlineData("undone-then-main", MergeState.NotMerged, false)]
    [InlineData("rebase-lost-merge", MergeState.NotMerged, false)]
    [InlineData("spaces", MergeState.NotMerged, true)]
    [InlineData("rolled-back", MergeState.NotMerged, false)]
    [InlineData("unmerged", MergeState.NotMerged, false)]
    [InlineData("in-develop", MergeState.NotMerged, false)]
    [InlineData("develop", MergeState.NotMerged, false)]
    [InlineData("undo-last", MergeState.NotMerged, false)]
    [InlineData("unrelated", MergeState.Unrelated)]
    public void Each_way_to_merge(string branch, MergeState state, bool? conflicts = null)
    {
        var b = matrix.Result.Branches.Single(x => x.Name == branch);
        Assert.Equal((state, conflicts), (b.Merge, b.Conflicts));
        Assert.Equal(b.IsMerged ? "main" : null, b.MergedInto);
        Assert.Equal(state is MergeState.MergedBySquash or MergeState.MergedEarlier ? matrix.Merges.GetValueOrDefault(branch) : null, b.MergedCommit);
        // The cheap answers come at once, the others are not guessed
        Assert.Equal(state is not (MergeState.Integration or MergeState.Merged or MergeState.NoCommits), matrix.Checking.Contains(branch));
    }

    [Fact]
    public void Temporary_objects_are_deleted() => Assert.Empty(Directory.EnumerateFileSystemEntries(matrix.Dir["scratch"]));

    [Fact]
    public async Task The_cache_answers_without_a_new_test()
    {
        var reader = GitRepo.Reader(matrix.Dir, out var git); var calls = new ConcurrentQueue<string>(); git.Started = a => calls.Enqueue(Step(a));
        var s = await reader.ReadAsync(matrix.Repo.Config("main"), null, RefreshScope.Everything, matrix.Cache, Ct);
        Assert.Equal(matrix.Result.Branches.Select(b => (b.Name, b.Merge, b.MergedInto, b.MergedCommit, b.Conflicts)), s.Branches.Select(b => (b.Name, b.Merge, b.MergedInto, b.MergedCommit, b.Conflicts)));
        Assert.Same(s, await reader.ResolveMergesAsync(matrix.Repo.Config("main"), s, matrix.Cache, Ct));
        Assert.DoesNotContain(calls, c => c is "cherry" or "merge-tree" or "diff-tree");
    }

    [Fact]
    public async Task The_target_is_named_and_a_branch_that_is_not_local_any_more_does_not_count()
    {
        var reader = GitRepo.Reader(matrix.Dir); var cache = new MemoryCache();
        async Task<BranchInfo> Get(string branch, params string[] local)
        {
            var c = matrix.Repo.Config(local);
            var s = await reader.ResolveMergesAsync(c, await reader.ReadAsync(c, null, RefreshScope.Everything, cache, Ct), cache, Ct);
            Assert.DoesNotContain(s.Branches, b => b.Merge == MergeState.Checking);
            return s.Branches.Single(b => b.Name == branch);
        }
        var b = await Get("in-develop", "main", "develop");
        Assert.Equal((MergeState.MergedByRebase, "develop"), (b.Merge, b.MergedInto));
        Assert.Equal("main", (await Get("squash-many", "main", "develop")).MergedInto);
        Assert.Equal((MergeState.NotMerged, null), ((await Get("in-develop", "main")).Merge, (await Get("in-develop", "main")).MergedInto));
    }
}

public sealed class MergeRefreshTests : IDisposable
{
    readonly TestFolder _dir = new();
    readonly MemoryCache _cache = new();
    readonly ConcurrentQueue<string> _calls = new();
    readonly GitRepo _repo;
    readonly string _start, _squash;
    RepoReader _reader;
    RepoSnapshot? _last;

    public MergeRefreshTests()
    {
        _repo = new GitRepo(_dir);
        _start = _repo.Commit("base", ("a.txt", "1\n2\n3\n4\n5\n6\n7\n8\n"), ("b.txt", "1\n2\n3\n"), ("c.txt", "1\n"));
        _repo.Run("switch", "-q", "-c", "squashed"); _repo.Commit("s1", ("a.txt", "x\n2\n3\n4\n5\n6\n7\n8\n")); _repo.Commit("s2", ("a.txt", "x\n2\n3\n4\n5\n6\n7\ny\n"));
        _repo.Run("switch", "-q", "-c", "open", "main"); _repo.Commit("o1", ("b.txt", "o\n2\n3\n")); _repo.Commit("o2", ("b.txt", "o\n2\np\n"));
        _repo.Run("switch", "-q", "main"); _repo.Run("merge", "-q", "--squash", "squashed"); _squash = _repo.Commit("squash");
        _reader = Reader();
    }

    public void Dispose() => _dir.Dispose();
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    RepoReader Reader() { var r = GitRepo.Reader(_dir, out var git); git.Started = a => _calls.Enqueue(MergeTests.Step(a)); return r; }

    async Task<(BranchInfo Open, BranchInfo Squashed)> Refresh(bool resolve = true)
    {
        _calls.Clear();
        _last = await _reader.ReadAsync(_repo.Config("main"), _last, RefreshScope.Everything, _cache, Ct);
        if (resolve) _last = await _reader.ResolveMergesAsync(_repo.Config("main"), _last, _cache, Ct);
        return (_last.Branches.Single(b => b.Name == "open"), _last.Branches.Single(b => b.Name == "squashed"));
    }

    [Fact]
    public async Task When_the_local_branch_moves_forward()
    {
        var (open, squashed) = await Refresh();
        Assert.Equal((MergeState.NotMerged, MergeState.MergedBySquash, _squash), (open.Merge, squashed.Merge, squashed.MergedCommit));

        // The same lines change again: the trial merge alone would find a conflict now
        _repo.Commit("later", ("a.txt", "z\n2\n3\n4\n5\n6\n7\nz\n"));
        _reader = Reader();                                          // the app started again
        (open, squashed) = await Refresh(resolve: false);
        Assert.Equal((MergeState.Checking, MergeState.MergedBySquash, _squash, "main"), (open.Merge, squashed.Merge, squashed.MergedCommit, squashed.MergedInto));
        (open, _) = await Refresh();
        Assert.Equal(MergeState.NotMerged, open.Merge);
        Assert.DoesNotContain(_calls, c => c is "cherry" or "merge-tree" or "diff-tree"); // the cache knows the files of the branch

        // A commit that touches no file of the open branch: the old answer is still right
        _repo.Commit("other file", ("c.txt", "2\n"));
        (open, squashed) = await Refresh();
        Assert.Equal((MergeState.NotMerged, false, MergeState.MergedBySquash), (open.Merge, open.Conflicts, squashed.Merge));
        Assert.DoesNotContain(_calls, c => c is "cherry" or "merge-tree");

        // A commit that touches one: test again
        _repo.Commit("conflict", ("b.txt", "q\n2\n3\n"));
        Assert.Equal((MergeState.NotMerged, true), ((await Refresh()).Open is var o ? (o.Merge, o.Conflicts) : default));
        _repo.Run("revert", "--no-edit", "HEAD"); _repo.Run("merge", "-q", "--squash", "open"); var merge = _repo.Commit("squash 2");
        Assert.Equal((MergeState.MergedBySquash, merge), ((await Refresh()).Open is var m ? (m.Merge, m.MergedCommit) : default));
    }

    [Fact]
    public async Task Without_protection_there_is_no_trial_merge()
    {
        _reader = GitRepo.Reader(_dir, out var git); git.Started = a => _calls.Enqueue(MergeTests.Step(a)); git.CanProtect = _ => false;
        _repo.Run("switch", "-q", "-c", "picked", "main"); _repo.Commit("p", ("c.txt", "9\n")); _repo.Run("switch", "-q", "main"); _repo.Commit("other", ("d.txt", "1\n")); _repo.Run("cherry-pick", "picked");
        var (open, squashed) = await Refresh();
        Assert.Equal((MergeState.NotMerged, null, MergeState.NotMerged, null), (open.Merge, open.Conflicts, squashed.Merge, squashed.Conflicts)); // unknown
        Assert.Equal(MergeState.MergedByRebase, _last!.Branches.Single(b => b.Name == "picked").Merge);                                         // needs no merge
        Assert.Contains("cherry", _calls); Assert.DoesNotContain("merge-tree", _calls);
        _reader = Reader();
        Assert.Equal(MergeState.MergedBySquash, (await Refresh()).Squashed.Merge);
    }

    [Theory]
    [InlineData("open^{tree}")] [InlineData("open:b.txt")]
    public async Task A_failed_test_is_not_stored(string missing)
    {
        var tip = _repo.Commit("conflict", ("b.txt", "q\n2\n3\n"));
        var oid = _repo.Run("rev-parse", missing);
        string file = Path.Combine(_repo.Git, "objects", oid[..2], oid[2..]), away = _dir["away"];
        File.Move(file, away);
        var (open, squashed) = await Refresh();
        Assert.Equal((MergeState.NotMerged, null, MergeState.MergedBySquash), (open.Merge, open.Conflicts, squashed.Merge)); // one bad branch does not hide the other
        Assert.Null(_cache.Get(_cache.Keys.Single(), open.Tip, tip));

        await Refresh();
        Assert.DoesNotContain(_calls, c => c is "cherry" or "merge-tree"); // not in each refresh

        File.Move(away, file);
        _reader = Reader();
        (open, _) = await Refresh();
        Assert.Equal((MergeState.NotMerged, true), (open.Merge, open.Conflicts));
        Assert.NotNull(_cache.Get(_cache.Keys.Single(), open.Tip, tip));
    }

    [Fact]
    public async Task When_the_local_branch_goes_back_the_merge_is_gone()
    {
        Assert.Equal(MergeState.MergedBySquash, (await Refresh()).Squashed.Merge);
        _repo.Run("reset", "-q", "--hard", _start); _repo.Commit("new way", ("c.txt", "3\n"));
        Assert.Equal(MergeState.Checking, (await Refresh(resolve: false)).Squashed.Merge);
        Assert.Equal(MergeState.NotMerged, (await Refresh()).Squashed.Merge);
    }

    [Fact]
    public async Task Merged_on_the_server_counts_as_merged()
    {
        _repo.Run("reset", "-q", "--hard", _start); _repo.AddOrigin();
        _repo.Run("merge", "-q", "--squash", "squashed"); var squash = _repo.Commit("squash"); _repo.Run("push", "-q");
        _repo.Run("reset", "-q", "--hard", _start); _repo.Commit("not pushed", ("c.txt", "3\n"));   // main and origin/main have both moved
        var (open, squashed) = await Refresh();
        Assert.Equal((MergeState.MergedBySquash, "main", squash), (squashed.Merge, squashed.MergedInto, squashed.MergedCommit));
        Assert.Equal(MergeState.NotMerged, open.Merge);
    }

    [Fact]
    public async Task A_branch_with_very_many_commits_is_not_compared_commit_by_commit()
    {
        var import = new System.Text.StringBuilder();
        for (int i = 1; i <= MergeDetector.MaxCherryCommits + 5; i++)
            import.Append($"commit refs/heads/long\ncommitter T <t@example.invalid> {1767225600 + i} +0000\ndata 1\nx\n{(i == 1 ? "from " + _start + "\n" : "")}M 100644 inline long.txt\ndata {i.ToString().Length}\n{i}\n\n");
        var file = _dir.Write("import.txt", import.ToString());
        using (var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", ["/c", GitRunner.Locate()!, "fast-import", "--quiet", "<", file]) { WorkingDirectory = _repo.Path, CreateNoWindow = true, UseShellExecute = false })!) { await p.WaitForExitAsync(Ct); Assert.Equal(0, p.ExitCode); }
        _repo.Run("branch", "-D", "open", "squashed");
        _calls.Clear();
        async Task<BranchInfo> Long() { _last = await _reader.ResolveMergesAsync(_repo.Config(), await _reader.ReadAsync(_repo.Config(), null, RefreshScope.Everything, _cache, Ct), _cache, Ct); return _last.Branches.Single(b => b.Name == "long"); }
        var b = await Long();
        Assert.Equal((MergeState.NotMerged, MergeDetector.MaxCherryCommits + 5), (b.Merge, b.Ahead));
        _repo.Run("merge", "-q", "--squash", "long"); _repo.Commit("squash");
        Assert.Equal(MergeState.MergedBySquash, (await Long()).Merge);
        Assert.DoesNotContain("cherry", _calls);
    }

    [Theory]
    [InlineData("info/attributes")] [InlineData("merge.default")] [InlineData("core.attributesFile")] [InlineData(".gitattributes")]
    public async Task A_merge_program_of_the_user_does_not_change_the_answer(string place)
    {
        var marker = _dir["ran.txt"].Replace('\\', '/'); const string rule = "*.txt merge=mine\n";
        // The configuration of the user, which counts in each repository
        string all = _dir["empty.gitconfig"]; void User(string key, string value) => _repo.Run("config", "--file", all, key, value);
        User("merge.mine.driver", $"touch '{marker}'; exit 1");
        if (place == "merge.default") User("merge.default", "mine");
        else if (place == "core.attributesFile") User("core.attributesFile", _dir.Write("attributes", rule));
        else if (place == "info/attributes") _dir.Write("repo/.git/info/attributes", rule);
        else _repo.Commit("attributes", (place, rule));
        _repo.Run("switch", "-q", "-c", "work", _start); _repo.Commit("w", ("a.txt", "1\n2\n3\n4\n5\n6\n7\nw\n")); _repo.Commit("w2", ("a.txt", "1\n2\n3\n4\n5\n6\nv\nw\n")); _repo.Run("switch", "-q", "main");
        // Both sides changed a.txt, thus a merge of its text is necessary
        var squash = _repo.Commit("squash", ("a.txt", "x\n2\n3\n4\n5\n6\nv\nw\n"));
        _repo.Run("branch", "-f", "squashed", _start); await Refresh();
        Assert.Equal((MergeState.MergedBySquash, squash), _last!.Branches.Single(b => b.Name == "work") is var w ? (w.Merge, w.MergedCommit) : default);
        Assert.False(File.Exists(marker));
        Assert.Throws<InvalidOperationException>(() => _repo.Run("merge-tree", "--write-tree", "main", "work"));
        Assert.True(File.Exists(marker));                                                             // proof that the test can fail
    }

    [Fact]
    public async Task Trial_merges_with_long_object_names()
    {
        var r = new GitRepo(_dir, "sha256", create: false); r.Run("init", "-q", "-b", "main", "--object-format=sha256"); r.Commit("base", ("a.txt", "1\n2\n3\n"));
        r.Run("switch", "-q", "-c", "work"); r.Commit("w1", ("a.txt", "x\n2\n3\n")); r.Commit("w2", ("a.txt", "x\n2\n3\ny\n"));
        r.Run("switch", "-q", "main"); r.Run("merge", "-q", "--squash", "work"); var squash = r.Commit("squash"); r.Commit("next", ("a.txt", "z\n2\n3\ny\n"));
        var s = await _reader.ResolveMergesAsync(r.Config(), await _reader.ReadAsync(r.Config(), null, RefreshScope.Everything, _cache, Ct), _cache, Ct);
        Assert.Equal((64, MergeState.MergedEarlier, squash), s.Branches.Single(b => b.Name == "work") is var w ? (w.Tip.Length, w.Merge, w.MergedCommit) : default);
    }

    [Fact]
    public async Task Only_the_present_answers_stay_in_the_cache()
    {
        var gone = (await Refresh()).Squashed.Tip; var key = _cache.Keys.Single();
        for (int i = 0; i < 3; i++) { _repo.Commit("next", ("c.txt", $"n{i}\n")); await Refresh(); }
        var tip = _repo.Run("rev-parse", "main");
        Assert.Equal(2, _cache.Count); Assert.NotNull(_cache.Get(key, gone, tip));                    // one line for each branch
        _repo.Run("branch", "-D", "squashed"); _repo.Run("branch", "squashed", "open"); _repo.Commit("b", ("b.txt", "7\n")); await Refresh();
        Assert.Equal(1, _cache.Count); Assert.Null(_cache.Get(key, gone, tip));
    }

    [Fact]
    public async Task A_history_that_is_cut_does_not_say_unrelated()
    {
        for (int i = 0; i < 3; i++) _repo.Commit("next", ("c.txt", $"n{i}\n"));
        _repo.RunIn(_dir.Path, "clone", "-q", "--depth", "1", "--no-single-branch", "file:///" + _repo.Path.Replace('\\', '/'), "shallow");
        var folder = _dir["shallow"]; _repo.RunIn(folder, "branch", "open", "origin/open"); _repo.RunIn(folder, "switch", "-q", "-c", "own", "main"); _repo.CommitIn(folder, "own", ("own.txt", "1")); _repo.CommitIn(folder, "own 2", ("own2.txt", "1"));
        _repo.RunIn(folder, "switch", "-q", "main"); _repo.RunIn(folder, "merge", "-q", "--squash", "own"); _repo.CommitIn(folder, "squash"); _repo.CommitIn(folder, "own again", ("own.txt", "2"));
        var c = new RepoConfig { Id = "r2", Path = folder };
        var s = await _reader.ResolveMergesAsync(c, await _reader.ReadAsync(c, null, RefreshScope.Everything, _cache, Ct), _cache, Ct);
        Assert.Equal((MergeState.NotMerged, null), s.Branches.Single(b => b.Name == "open") is var o ? (o.Merge, o.Conflicts) : default);
        Assert.Equal(MergeState.MergedEarlier, s.Branches.Single(b => b.Name == "own").Merge);
        Assert.Null(_cache.GetOpenBefore(_cache.Keys.Single(), s.Branches.Single(b => b.Name == "open").Tip)); // unknown is not stored: a later fetch can bring the rest
    }

    [Theory]
    [InlineData("tree:0", false)] [InlineData("blob:none", true)]
    public async Task A_clone_without_the_old_folders(string filter, bool complete)
    {
        for (int i = 0; i < 3; i++) _repo.Commit("next", ("c.txt", $"n{i}\n"));
        _repo.Run("config", "uploadpack.allowFilter", "true");
        _repo.RunIn(_dir.Path, "clone", "-q", "--filter=" + filter, "file:///" + _repo.Path.Replace('\\', '/'), "partial");
        var folder = _dir["partial"];
        foreach (var name in (string[])["mine", "own"])
        {
            _repo.RunIn(folder, "switch", "-q", "-c", name, "main"); _repo.CommitIn(folder, name + " 1", (name + ".txt", "1")); _repo.CommitIn(folder, name + " 2", (name + "2.txt", "1"));
            _repo.RunIn(folder, "switch", "-q", "main");
        }
        _repo.RunIn(folder, "merge", "-q", "--squash", "own"); var squash = _repo.CommitIn(folder, "squash");
        _repo.RunIn(folder, "branch", "--no-track", "old", "origin/open");
        var c = new RepoConfig { Id = "r2", Path = folder };
        var s = await _reader.ResolveMergesAsync(c, await _reader.ReadAsync(c, null, RefreshScope.Everything, _cache, Ct), _cache, Ct);
        Assert.Equal([("main", MergeState.Integration), ("mine", MergeState.NotMerged), ("old", MergeState.NotMerged), ("own", MergeState.MergedBySquash)], s.Branches.Select(b => (b.Name, b.Merge)));
        Assert.Equal((squash, complete), (s.Branches[3].MergedCommit, s.Error is null));
    }

    /// <summary>The newest branch needs only the commits after the damage, the old one needs all of them.</summary>
    [Fact]
    public async Task One_damaged_old_commit_does_not_stop_the_test()
    {
        var damaged = _repo.Commit("damaged", ("c.txt", "2\n"));
        _repo.Commit("next", ("c.txt", "3\n"));
        _repo.Run("switch", "-q", "-c", "late"); _repo.Commit("l1", ("late.txt", "1")); _repo.Commit("l2", ("late.txt", "2"));
        _repo.Run("switch", "-q", "-c", "later", "main"); _repo.Commit("k1", ("k.txt", "1")); _repo.Commit("k2", ("k.txt", "2"));
        _repo.Run("switch", "-q", "main"); _repo.Run("merge", "-q", "--squash", "later"); var squash = _repo.Commit("squash later"); _repo.Commit("again", ("k.txt", "3"));
        var tip = _repo.Run("rev-parse", "main"); var tree = _repo.Run("rev-parse", damaged + "^{tree}");
        string file = Path.Combine(_repo.Git, "objects", tree[..2], tree[2..]), away = _dir["away"];
        File.Move(file, away);
        await Refresh();
        BranchInfo Get(string name) => _last!.Branches.Single(b => b.Name == name);
        Assert.Equal([MergeState.NotMerged, MergeState.MergedEarlier, MergeState.NotMerged, MergeState.MergedBySquash], new[] { "late", "later", "open", "squashed" }.Select(n => Get(n).Merge));
        Assert.Equal((squash, RepoState.Ok), (Get("later").MergedCommit, _last!.State));
        Assert.StartsWith("The merge test is not complete: ", _last.Error);
        var key = _cache.Keys.Single();
        Assert.NotNull(_cache.Get(key, Get("late").Tip, tip)); Assert.Null(_cache.Get(key, Get("open").Tip, tip)); // the merge can be in a commit that git did not reach

        await Refresh();
        Assert.StartsWith("The merge test is not complete: ", _last.Error);
        Assert.DoesNotContain(_calls, c => c is "cherry" or "merge-tree"); // not in each refresh
        File.Move(away, file);
        _reader = Reader();
        Assert.Equal((MergeState.NotMerged, null), ((await Refresh()).Open.Merge, _last.Error));
        Assert.NotNull(_cache.Get(key, Get("open").Tip, tip));
    }

    [Fact]
    public async Task A_step_that_takes_too_long_does_not_stop_the_others()
    {
        _repo.Run("switch", "-q", "-c", "away", "main"); _repo.Commit("a long title for this work", ("away.txt", "1")); _repo.Run("reset", "-q", "--hard", "main"); _repo.Run("switch", "-q", "main");
        _reader = GitRepo.Reader(_dir, out var git);
        // The log of the whole branch main, and the search for copies of the commits that the reset took away
        git.Started = a => { if (a.Contains("--first-parent") || a[0] == "log" && a.Contains("--ignore-missing")) throw new TimeoutException("too long"); };
        var (open, squashed) = await Refresh();
        Assert.Equal((MergeState.NotMerged, null, MergeState.MergedBySquash), (open.Merge, open.Conflicts, squashed.Merge)); // the trial merge into the last commit needs no log
        BranchInfo Away() => _last!.Branches.Single(b => b.Name == "away");
        Assert.Equal((MergeState.NoCommits, 1, "The merge test is not complete: too long"), (Away().Merge, Away().DroppedCommits, _last!.Error)); // without a proof the commit is lost
        _reader = Reader(); (open, _) = await Refresh();
        Assert.Equal((MergeState.NotMerged, false, 1, null), (open.Merge, open.Conflicts, Away().DroppedCommits, _last.Error));
    }

    [Fact]
    public async Task Without_a_place_for_temporary_objects_the_answer_is_not_merged()
    {
        _dir.Write("scratch", "a file in place of the folder");
        var (open, squashed) = await Refresh();
        Assert.Equal((MergeState.NotMerged, MergeState.NotMerged, RepoState.Ok), (open.Merge, squashed.Merge, _last!.State));
        Assert.StartsWith("The merge test is not complete: ", _last.Error);
        Assert.Equal(0, _cache.Count);
    }

    [Fact]
    public async Task Cancel_leaves_no_temporary_objects()
    {
        using var stop = new CancellationTokenSource();
        var reader = GitRepo.Reader(_dir, out var git); git.Started = a => { if (a[0] == "merge-tree") stop.Cancel(); };
        var s = await reader.ReadAsync(_repo.Config(), null, RefreshScope.Everything, _cache, Ct);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.ResolveMergesAsync(_repo.Config(), s, _cache, stop.Token));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_dir["scratch"]));
    }
}
