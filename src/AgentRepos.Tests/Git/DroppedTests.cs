using System.Collections.Concurrent;
using AgentRepos.Core.Git;
using AgentRepos.Core.Model;

namespace AgentRepos.Tests.Git;

/// <summary>Commits that a reset took away: told when only the reflog has them, and never when the work is at another place.</summary>
public sealed class DroppedTests : IDisposable
{
    readonly TestFolder _dir = new();
    readonly MemoryCache _cache = new();
    readonly ConcurrentQueue<string> _calls = new();
    readonly GitRepo _repo;
    RepoReader _reader;
    public DroppedTests() { _repo = new GitRepo(_dir); _repo.Commit("base", [.. "abcdefghijklmn".Select(c => ($"{c}.txt", Lines()))]); _reader = Reader(); }
    public void Dispose() => _dir.Dispose();
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    RepoReader Reader() { var r = GitRepo.Reader(_dir, out var git); git.Started = a => _calls.Enqueue(MergeTests.Step(a)); return r; }

    static string Lines(params (int Line, string Text)[] changes) => string.Concat(Enumerable.Range(1, 20).Select(i => (changes.FirstOrDefault(c => c.Line == i).Text ?? "line " + i) + "\n"));
    static string Feature(string end = "last") => Lines() + "one\ntwo\nthree\nfour\nfive\n" + end + "\n";

    async Task<RepoSnapshot> Scan(RepoSnapshot? last = null, RefreshParts parts = RefreshParts.All)
    {
        _calls.Clear();
        return await _reader.ResolveMergesAsync(_repo.Config("main"), await _reader.ReadAsync(_repo.Config("main"), last, new(parts), _cache, Ct), _cache, Ct);
    }

    [Fact]
    public async Task Branches_after_a_reset()
    {
        var lost = new Dictionary<string, (string, int)>();
        void Branch(string name, params (string File, string Text)[] files) { _repo.Run("switch", "-q", "-c", name, "main"); if (files.Length > 0) _repo.Commit(name, files); }
        void Reset(string to, string mode = "--hard") => _repo.Run("reset", "-q", mode, to);
        string Tip() => _repo.Run("rev-parse", "HEAD");

        Branch("lost", ("a.txt", Feature())); _repo.Commit("lost 2", ("a.txt", Feature("end"))); lost["lost"] = (Tip(), 2); Reset("main");
        Branch("forced", ("b.txt", Feature())); lost["forced"] = (Tip(), 1); _repo.Run("switch", "-q", "main"); _repo.Run("branch", "-f", "forced", "main");
        Branch("half", ("c.txt", Feature())); _repo.Commit("half 2", ("c2.txt", "1\n")); lost["half"] = (Tip(), 1); Reset("HEAD~1");
        Branch("other-work", ("d.txt", Feature())); lost["other-work"] = (Tip(), 1); Reset("main"); _repo.Commit("small", ("d.txt", Lines((1, "x"))));
        // The work is at another place
        Branch("again", ("e.txt", Feature())); Reset("main"); _repo.Commit("again", ("e.txt", Feature())); _repo.Commit("more", ("e.txt", Feature("more")));
        Branch("better", ("f.txt", Feature())); Reset("HEAD~1", "--soft"); _repo.Commit("better", ("f.txt", Feature("better")));
        Branch("moved", ("g.txt", Feature())); Reset("main"); Branch("moved-to", ("g.txt", Feature("moved")), ("g2.txt", "1\n"));
        Branch("kept", ("h.txt", Feature())); _repo.Run("branch", "keeper"); Reset("main");
        Branch("tagged", ("i.txt", Feature())); _repo.Run("tag", "-a", "-m", "t", "v1"); Reset("main");
        Branch("back", ("j.txt", Feature())); Reset("HEAD~1"); Reset("HEAD@{1}");
        Branch("amended", ("k.txt", Feature())); _repo.Write("k.txt", Feature("amend")); _repo.Run("commit", "-q", "-a", "--amend", "--no-edit");
        Branch("rebased", ("l.txt", Feature()));
        Branch("squashed", ("m.txt", Feature())); _repo.Commit("squashed 2", ("m.txt", Feature("end")));
        Branch("merged", ("n.txt", Feature()));
        Branch("unused"); Reset("main");
        _repo.Run("switch", "-q", "main"); _repo.Run("merge", "-q", "--squash", "squashed"); var squash = _repo.Commit("squash"); _repo.Run("merge", "-q", "--no-ff", "-m", "m", "merged");
        foreach (var n in (string[])["squashed", "merged"]) { _repo.Run("switch", "-q", n); Reset("main"); }
        _repo.Run("switch", "-q", "rebased"); _repo.Run("rebase", "-q", "main"); _repo.Run("switch", "-q", "main");

        var open = new HashSet<string> { "half", "other-work", "again", "better", "moved-to", "keeper", "back", "amended", "rebased" };
        void Check(RepoSnapshot s) => Assert.All(s.Branches, b =>
        {
            Assert.Equal((b.Name, lost.TryGetValue(b.Name, out var l) ? l : (null, 0)), (b.Name, (b.DroppedTip, b.DroppedCommits)));
            Assert.Equal((b.Name, b.Name switch { "main" => MergeState.Integration, "merged" => MergeState.Merged, "squashed" => MergeState.MergedBySquash, _ => open.Contains(b.Name) ? MergeState.NotMerged : MergeState.NoCommits }), (b.Name, b.Merge));
            Assert.Equal(b.Name == "squashed" ? squash : null, b.MergedCommit);
        });
        var first = await _reader.ReadAsync(_repo.Config("main"), null, RefreshScope.Everything, _cache, Ct);
        Assert.Equal(["forced", "lost", "moved", "squashed"], first.Branches.Where(b => b.Merge == MergeState.Checking && !open.Contains(b.Name)).Select(b => b.Name)); // not told as merged or empty before the test
        var s = await Scan(); Check(s);
        Check(s = await Scan(s)); Assert.DoesNotContain(_calls, c => c is "diff-tree" or "merge-tree" or "cherry" or "rev-list");
        _repo.Commit("next", ("z.txt", "1\n")); Check(s = await Scan(s));
        _reader = Reader(); Check(s = await Scan(s)); Assert.DoesNotContain(_calls, c => c is "merge-tree" or "cherry");
        // The user brings the commits back
        _repo.Run("branch", "rescue", lost["lost"].Item1); s = await Scan(s);
        Assert.Equal((MergeState.NoCommits, null, 0), s.Branches.Single(b => b.Name == "lost") is var x ? (x.Merge, x.DroppedTip, x.DroppedCommits) : default);
    }

    [Fact]
    public async Task Commits_that_were_written_again_are_not_lost()
    {
        void Branch(string name, string title, params (string File, string Text)[] files) { _repo.Run("switch", "-q", "-c", name, "main"); _repo.Commit(title, files); }
        string Drop() { var tip = _repo.Run("rev-parse", "HEAD"); _repo.Run("reset", "-q", "--hard", "main"); return tip; }

        // A rebase or an amend: the same title and author time, although the content became another one
        Branch("rewritten", "Write the report", ("a.txt", Feature())); _repo.Run("cherry-pick", Drop()); _repo.Write("a.txt", Lines((1, "x"))); _repo.Run("commit", "-q", "-a", "--amend", "--no-edit");
        Branch("same-title", "Export the invoices", ("b.txt", Feature())); Drop(); _repo.Commit("Export the invoices", ("b.txt", Feature("the end")));
        Branch("same-files", "First try of the import", ("c.txt", Feature())); Drop(); _repo.Commit("Import", ("c.txt", Feature())); _repo.Commit("Other content", ("c.txt", Lines((1, "x"))));
        _repo.Run("switch", "-q", "main"); _repo.Run("branch", "side"); _repo.Run("switch", "-q", "side"); _repo.Commit("side", ("d.txt", Feature())); _repo.Run("switch", "-q", "-c", "only-merge", "main"); _repo.Commit("Own", ("e.txt", "1\n"));
        _repo.Run("merge", "-q", "--no-ff", "-m", "Merge side", "side"); _repo.Run("reset", "-q", "--hard", "HEAD~1");
        // The title is the same, and the content is another one
        Branch("title-only", "Export the numbers", ("f.txt", Feature())); var title = Drop(); _repo.Commit("Export the numbers", ("f.txt", Lines((1, "x"))));
        // One of two commits has a copy
        Branch("half", "Read the settings", ("g.txt", Feature())); _repo.Commit("Write the settings", ("g2.txt", Feature())); var half = Drop(); _repo.Commit("Read the settings", ("g.txt", Feature()));
        _repo.Run("switch", "-q", "main");

        var s = await Scan();
        Assert.Equal([("half", half, 1), ("title-only", title, 1)], s.Branches.Where(b => b.DroppedTip is not null).Select(b => (b.Name, b.DroppedTip!, b.DroppedCommits)));
        await Scan(s); Assert.DoesNotContain("log", _calls);
    }

    [Fact]
    public async Task Detached_worktrees_that_left_their_commits()
    {
        string At(string name, params string[] args) => _repo.RunIn(_dir[name], args);
        foreach (var n in (string[])["left", "reset", "named", "picked", "stays"]) { _repo.Run("worktree", "add", "-q", "--detach", "../" + n, "main"); _repo.CommitIn(_dir[n], n, (n + ".txt", Feature())); }
        string left = At("left", "rev-parse", "HEAD"), reset = At("reset", "rev-parse", "HEAD");
        At("left", "switch", "-q", "--detach", "main"); At("reset", "reset", "-q", "--hard", "main");
        At("named", "switch", "-q", "-c", "named"); _repo.CommitIn(_dir["named"], "named 2", ("named2.txt", "1\n")); At("named", "switch", "-q", "--detach", "main");
        _repo.Run("cherry-pick", At("picked", "rev-parse", "HEAD")); At("picked", "switch", "-q", "--detach", "main");

        var s = await Scan();
        void Check() => Assert.Equal([("", null, 0, 0), ("left", left, 1, 0), ("named", null, 0, 0), ("picked", null, 0, 0), ("reset", reset, 1, 0), ("stays", null, 0, 1)], s.Worktrees.Select(w => (w.Id, w.DroppedTip, w.DroppedCommits, w.UniqueCommits)));
        Check();
        s = await Scan(s, RefreshParts.Worktrees); Check();
        s = await Scan(s, RefreshParts.Refs | RefreshParts.Status); Check();
        _repo.Run("branch", "rescue", left); s = await Scan(s);
        Assert.Equal([reset], s.Worktrees.Select(w => w.DroppedTip).OfType<string>());
        // A branch in the folder does not bring the commits back
        At("reset", "switch", "-q", "-c", "new"); s = await Scan(s);
        Assert.Equal([reset], s.Worktrees.Select(w => w.DroppedTip).OfType<string>());
    }

    [Fact]
    public async Task Commits_that_git_deleted_in_part_do_not_stop_the_scan()
    {
        string One(string name) { _repo.Run("switch", "-q", "-c", name, "main"); _repo.Commit(name, (name + ".txt", Feature())); _repo.Commit(name + " 2", (name + ".txt", Feature("2"))); var tip = _repo.Run("rev-parse", "HEAD"); _repo.Run("reset", "-q", "--hard", "main"); return tip; }
        string good = One("good"), bad = One("bad"), first = _repo.Run("rev-parse", bad + "~1");
        File.SetAttributes(Path.Combine(_repo.Git, "objects", first[..2], first[2..]), FileAttributes.Normal); File.Delete(Path.Combine(_repo.Git, "objects", first[..2], first[2..]));
        var s = await Scan();
        Assert.Equal((RepoState.Ok, null), (s.State, s.Error));
        void Check() => Assert.Equal([("bad", MergeState.NoCommits, null), ("good", MergeState.NoCommits, good), ("main", MergeState.Integration, null)], s.Branches.Select(b => (b.Name, b.Merge, b.DroppedTip)));
        Check();
        // The search for the bad one is done only once
        _repo.Run("switch", "-q", "main"); _repo.Commit("next"); s = await Scan(s); Check();
        Assert.Equal(1, _calls.Count(c => c == "rev-list"));
    }

    [Fact]
    public async Task Without_a_reset_there_is_no_more_work()
    {
        _repo.Run("switch", "-q", "-c", "feat/x"); _repo.Commit("x", ("a.txt", Feature())); _repo.Run("switch", "-q", "main"); _repo.Run("merge", "-q", "--ff-only", "feat/x");
        Assert.Equal(MergeState.Merged, (await Scan()).Branches[0].Merge);
        Assert.Equal(1, _calls.Count(c => c == "rev-list"));
        Assert.DoesNotContain(_calls, c => c is "diff-tree" or "merge-tree" or "cherry");
    }

    [Fact]
    public void Changes_in_the_answer_of_diff_tree()
    {
        string one = new('1', 40), two = new('2', 40), blob = new('a', 40);
        var c = RepoReader.ParsePatches($"{one}\ndiff --git a/x y b/x y\nindex {two}..{blob} 100644\n--- a/x y\n+++ b/x y\n@@ -1 +1,3 @@\n---- old\n+  new\n+\n+}}\n\\ No newline at end of file\ndiff --git a/y b/y\nindex {two}..{blob} 100644\nBinary files a/y and b/y differ\n"
            + $"{two}\ndiff --cc z\nindex {one},{two}..{blob}\n--- a/z\n+++ b/z\n@@@ -5,1 -5,1 +5,3 @@@\n- ours\n -theirs\n++both\n+ ours too\n{one}\n");
        Assert.Equal([one, two, one], c.Select(x => x.Commit));
        Assert.Equal(["x y", "y"], c[0].Files.Keys);
        Assert.Equal((true, "+new", "---- old", blob), c[0].Files["x y"] is var x ? (x.IsText, string.Join('|', x.Added), string.Join('|', x.Removed), x.Blob) : default);
        Assert.Equal((false, 0, blob), c[0].Files["y"] is var y ? (y.IsText, y.Work.Count, y.Blob) : default);
        Assert.Equal((true, "+both", 0, blob), c[1].Files["z"] is var z ? (z.IsText, string.Join('|', z.Added), z.Removed.Count, z.Blob) : default);
        Assert.Empty(c[2].Files);
    }
}
