using System.Collections.Concurrent;
using AgentRepos.Core.Git;
using AgentRepos.Core.Model;

namespace AgentRepos.Tests.Git;

/// <summary>
/// Commits that only a reflog has, whatever brought them there: a rebase, a fast-forward, a detached HEAD or a line without a text. The other half
/// of these tests is normal work, which must stay quiet.
/// </summary>
public sealed class LostCommitTests : IDisposable
{
    readonly TestFolder _dir = new();
    readonly MemoryCache _cache = new();
    readonly ConcurrentQueue<string> _calls = new();
    GitRepo _repo;
    RepoReader _reader;
    public LostCommitTests() { _repo = new GitRepo(_dir); _repo.Commit("base", ("a.txt", Text("a")), ("b.txt", Text("b")), ("c.txt", Text("c"))); _reader = Reader(); }
    public void Dispose() => _dir.Dispose();
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    RepoReader Reader() { var r = GitRepo.Reader(_dir, out var git); git.Started = a => _calls.Enqueue(a.Contains("--always") ? "lines" : a[0] == "log" && a.Contains("--ignore-missing") ? "commits" : MergeTests.Step(a)); return r; }

    /// <summary>Lines that are in no other text.</summary>
    static string Text(string name, int lines = 20) => string.Concat(Enumerable.Range(1, lines).Select(i => $"{name} line {i}\n"));
    string Tip(string? folder = null) => _repo.RunIn(folder ?? _repo.Path, "rev-parse", "HEAD");
    void Start(string branch, string from = "main") => _repo.Run("switch", "-q", "-c", branch, from);
    void Reset(string to, string mode = "--hard") => _repo.Run("reset", "-q", mode, to);
    /// <summary>A rebase -i with a script for sed in place of the user.</summary>
    void Rebase(string script, params string[] args) => _repo.Run(["-c", "sequence.editor=sed -i '" + script + "'", "-c", "core.editor=true", "rebase", "-q", "-i", .. args]);

    async Task<RepoSnapshot> Scan(RepoSnapshot? last = null, RefreshParts parts = RefreshParts.Refs | RefreshParts.Worktrees)
    {
        _calls.Clear();
        return await _reader.ResolveMergesAsync(_repo.Config("main"), await _reader.ReadAsync(_repo.Config("main"), last, new(parts), _cache, Ct), _cache, Ct);
    }

    static (string Name, string? Tip, int Commits)[] Lost(RepoSnapshot s) =>
        [.. s.Branches.Where(b => b.DroppedCommits > 0).Select(b => (b.Name, b.DroppedTip, b.DroppedCommits)), .. s.Worktrees.Where(w => w.DroppedCommits > 0).Select(w => ("/" + w.Id, w.DroppedTip, w.DroppedCommits))];
    static MergeState State(RepoSnapshot s, string branch) => s.Branches.Single(b => b.Name == branch).Merge;

    // ---------- a rebase and other moves ----------

    [Fact]
    public async Task A_rebase_that_leaves_commits_out()
    {
        Start("skipped"); var parser = _repo.Commit("Write the parser", ("a.txt", Text("parser")));
        Start("dropped"); Reset("main"); var lexer = _repo.Commit("Write the lexer", ("lexer.txt", Text("lexer"))); _repo.Commit("Write the printer", ("printer.txt", Text("printer")));
        Start("onto", "main"); var tables = _repo.Commit("Make the tables", ("tables.txt", Text("tables"))); _repo.Commit("Fill the tables", ("fill.txt", Text("fill")));
        Start("no-text", "main"); var draft = _repo.Commit("First draft", ("draft.txt", Text("draft")));
        Start("merged", "main"); var cache = _repo.Commit("Add a cache", ("cache.txt", Text("cache"))); _repo.Commit("Use less memory", ("memory.txt", Text("memory")));
        _repo.Run("switch", "-q", "main"); _repo.Commit("Other parser", ("a.txt", Text("other"))); _repo.Run("update-ref", "refs/heads/no-text", "main");
        _repo.Run("switch", "-q", "skipped"); Assert.Throws<InvalidOperationException>(() => _repo.Run("rebase", "-q", "main")); _repo.Run("rebase", "--skip");
        _repo.Run("switch", "-q", "dropped"); Rebase("1s/pick/drop/", "main");
        _repo.Run("switch", "-q", "onto"); _repo.Run("rebase", "-q", "--onto", "main", "HEAD~1");
        _repo.Run("switch", "-q", "merged"); Rebase("1s/pick/drop/", "main"); _repo.Run("switch", "-q", "main"); _repo.Run("merge", "-q", "--no-ff", "-m", "m", "merged");

        var first = await _reader.ReadAsync(_repo.Config("main"), null, new(RefreshParts.Refs), _cache, Ct);
        Assert.All(first.Branches.Where(b => b.Name is "skipped" or "no-text" or "merged"), b => Assert.Equal(MergeState.Checking, b.Merge)); // not told as merged before the answer is known
        var s = await Scan();
        Assert.Equal([("dropped", lexer, 1), ("merged", cache, 1), ("no-text", draft, 1), ("onto", tables, 1), ("skipped", parser, 1)], Lost(s));
        Assert.Equal([MergeState.NotMerged, MergeState.Merged, MergeState.NoCommits, MergeState.NotMerged, MergeState.NoCommits], new[] { "dropped", "merged", "no-text", "onto", "skipped" }.Select(n => State(s, n)));
        Assert.Equal(Lost(s), Lost(await Scan(s))); Assert.Equal(["for-each-ref"], _calls);
    }

    [Fact]
    public async Task A_pull_with_rebase_that_leaves_a_commit_out()
    {
        _repo.AddOrigin(); _repo.RunIn(_dir.Path, "clone", "-q", "origin.git", "other"); _repo.CommitIn(_dir["other"], "Theirs", ("a.txt", Text("theirs"))); _repo.RunIn(_dir["other"], "push", "-q");
        var mine = _repo.Commit("Mine", ("a.txt", Text("mine"))); _repo.Commit("Kept", ("kept.txt", Text("kept")));
        Assert.Throws<InvalidOperationException>(() => _repo.Run("pull", "-q", "--rebase")); _repo.Run("rebase", "--skip");
        Assert.Equal([("main", mine, 1)], Lost(await Scan()));
    }

    /// <summary>Each branch is written again in another way, and main goes on in the meantime.</summary>
    [Fact]
    public async Task Normal_work_loses_nothing()
    {
        Start("amended"); _repo.Commit("Read the file", ("r.txt", Text("read")));
        for (int i = 0; i < 8; i++) { _repo.Write("r.txt", Text("read " + i)); _repo.Run("commit", "-q", "-a", "--amend", "-m", "Read the file, try " + i); }
        _repo.Write("r.txt", "all\n"); _repo.Run("commit", "-q", "-a", "--amend", "--reset-author", "-m", "Read all files");
        Start("moved", "main"); _repo.Commit("One", ("one.txt", Text("one"))); _repo.Commit("Two", ("a.txt", Text("two")));
        Start("squashed", "main"); _repo.Commit("Three", ("three.txt", Text("three"))); _repo.Commit("Four", ("three.txt", Text("four"))); _repo.Commit("Five", ("five.txt", Text("five")));
        Start("fixed", "main"); _repo.Commit("Six", ("six.txt", Text("six"))); _repo.Commit("Seven", ("seven.txt", Text("seven"))); _repo.Commit("fixup! Six", ("six.txt", Text("six") + "a correction\n"));
        Start("named", "main"); _repo.Commit("wip", ("eight.txt", Text("eight"))); _repo.Commit("wip", ("nine.txt", Text("nine")));
        Start("soft", "main"); _repo.Commit("Ten", ("ten.txt", Text("ten"))); _repo.Commit("Eleven", ("ten.txt", Text("eleven"))); Reset("main", "--soft"); _repo.Commit("All of it", ("ten.txt", Text("eleven") + "one more\n"));
        Start("split", "main"); _repo.Commit("Twelve", ("12a.txt", Text("12a")), ("12b.txt", Text("12b"))); Reset("main", "--mixed");
        foreach (var f in (string[])["12a.txt", "12b.txt"]) { _repo.Run("add", f); _repo.Run("commit", "-q", "-m", "Part " + f); }
        Start("edited", "main"); _repo.Commit("Edit me", ("16a.txt", Text("16a")), ("16b.txt", Text("16b"))); _repo.Commit("After it", ("17.txt", Text("17")));
        Start("there", "main"); var there = _repo.Commit("Thirteen", ("b.txt", Text("thirteen")));
        Start("picked", "main"); _repo.Commit("Fourteen", ("14.txt", Text("14"))); _repo.Commit("Fifteen", ("15.txt", Text("15"))); Start("copy", "main"); _repo.Run("cherry-pick", "picked~1", "picked"); _repo.Run("switch", "-q", "picked"); Reset("main");
        Start("old-name", "main"); _repo.Commit("Named", ("18.txt", Text("18"))); _repo.Run("branch", "-m", "new-name"); _repo.Run("checkout", "-q", "-B", "new-name"); _repo.Run("commit", "-q", "--amend", "-m", "Named better");
        Start("back", "main"); _repo.Commit("Gone and back", ("19.txt", Text("19"))); Reset("HEAD~1"); Reset("HEAD@{1}");
        Start("stopped", "main"); _repo.Commit("Will be in conflict", ("c.txt", Text("stopped")));

        _repo.Run("switch", "-q", "main"); _repo.Commit("Main goes on", ("c.txt", Text("next")), ("a.txt", Text("next"))); _repo.Run("cherry-pick", there);
        _repo.Run("switch", "-q", "moved"); Assert.Throws<InvalidOperationException>(() => _repo.Run("rebase", "-q", "main")); _repo.Write("a.txt", Text("both")); _repo.Run("add", "-A"); _repo.Run("-c", "core.editor=true", "rebase", "--continue");
        _repo.Run("switch", "-q", "squashed"); Rebase("2,$s/pick/squash/", "main");
        _repo.Run("switch", "-q", "fixed"); Rebase("", "--autosquash", "main");
        _repo.Run("switch", "-q", "named"); _repo.Run("-c", "sequence.editor=sed -i s/pick/reword/", "-c", "core.editor=sed -i s/wip/Better/", "rebase", "-q", "-i", "main");
        _repo.Run("switch", "-q", "edited"); Rebase("1s/pick/edit/", "main"); Reset("HEAD~1", "--mixed");
        foreach (var f in (string[])["16a.txt", "16b.txt"]) { _repo.Run("add", f); _repo.Run("commit", "-q", "-m", "Part " + f); }
        _repo.Run("rebase", "--continue");
        _repo.Run("switch", "-q", "there"); _repo.Run("rebase", "-q", "main");
        _repo.Run("switch", "-q", "stopped"); Assert.Throws<InvalidOperationException>(() => _repo.Run("rebase", "-q", "main")); _repo.Run("rebase", "--abort");
        _repo.Run("switch", "-q", "main");

        var s = await Scan();
        Assert.Empty(Lost(s));
        Assert.Equal((MergeState.MergedByRebase, "main"), s.Branches.Single(b => b.Name == "there") is var t ? (t.Merge, t.MergedInto) : default);
        _reader = Reader(); Assert.Empty(Lost(await Scan(s)));
    }

    /// <summary>git works without a branch until the end.</summary>
    [Fact]
    public async Task A_rebase_that_is_not_finished()
    {
        Start("long"); _repo.Commit("First", ("first.txt", Text("first"))); _repo.Commit("Second", ("a.txt", Text("second")));
        _repo.Run("switch", "-q", "main"); _repo.Commit("Next", ("a.txt", Text("next"))); _repo.Run("worktree", "add", "-q", "--detach", "../wt", "long");
        foreach (var folder in (string[])[_repo.Path, _dir["wt"]])
        {
            if (folder == _repo.Path) _repo.Run("switch", "-q", "long");
            Assert.Throws<InvalidOperationException>(() => _repo.RunIn(folder, "rebase", "-q", "main")); Assert.Empty(Lost(await Scan()));
            _repo.Write("a.txt", Text("both"), folder); _repo.RunIn(folder, "add", "-A"); _repo.RunIn(folder, "-c", "core.editor=true", "rebase", "--continue"); Assert.Empty(Lost(await Scan()));
        }
    }

    /// <summary>The commits were made here and pushed. The remote squashed them, somebody changed a line there, and the branch on the remote is gone.</summary>
    [Fact]
    public async Task Work_that_was_merged_on_the_remote()
    {
        _repo.AddOrigin(); _repo.RunIn(_dir.Path, "clone", "-q", "origin.git", "other"); var other = _dir["other"];
        _repo.Run("worktree", "add", "-q", "--detach", "../wt", "main"); var folder = _dir["wt"];
        _repo.CommitIn(folder, "Draft", ("work.txt", Text("draft"))); _repo.CommitIn(folder, "Write it", ("work.txt", Text("work")), ("more.txt", Text("more")));
        _repo.RunIn(folder, "push", "-q", "origin", "HEAD:refs/heads/work"); Start("local", Tip(folder)); _repo.Run("switch", "-q", "main");
        _repo.RunIn(other, "fetch", "-q"); _repo.RunIn(other, "merge", "-q", "--squash", "origin/work"); _repo.CommitIn(other, "Work (#1)", ("work.txt", Text("work", 19) + "their line\n"));
        _repo.RunIn(other, "push", "-q", "origin", "HEAD:main", ":refs/heads/work");
        _repo.Run("fetch", "-q", "--prune"); _repo.RunIn(folder, "switch", "-q", "--detach", "origin/main"); _repo.Run("switch", "-q", "local"); Reset("origin/main");
        Assert.Empty(Lost(await Scan()));
    }

    // ---------- more than one loss ----------

    [Fact]
    public async Task A_later_reset_does_not_hide_an_earlier_loss()
    {
        Start("feature"); var parser = _repo.Commit("Write the parser", ("parser.txt", Text("parser"))); Reset("main");
        var s = await Scan(); Assert.Equal([("feature", parser, 1)], Lost(s));
        _repo.Commit("Lexer", ("lexer.txt", Text("lexer"))); s = await Scan(s); Assert.Equal([("feature", parser, 1)], Lost(s));
        Reset("HEAD~1", "--soft"); _repo.Commit("Write the lexer", ("lexer.txt", Text("lexer")));
        s = await Scan(s); Assert.Equal([("feature", parser, 1)], Lost(s));
        // A second loss with two versions of its last commit
        _repo.Commit("Tables", ("tables.txt", Text("tables"))); _repo.Commit("Fill", ("fill.txt", Text("fill"))); _repo.Run("commit", "-q", "--amend", "-m", "Fill the tables"); var fill = Tip(); Reset("HEAD~2");
        s = await Scan(s); Assert.Equal([("feature", fill, 3)], Lost(s));
        Assert.Equal([parser], s.Branches.Single(b => b.Name == "feature").OtherDroppedTips);
        _repo.Run("switch", "-q", "main"); _repo.Run("merge", "-q", "--no-ff", "-m", "m", "feature");
        s = await Scan(s); Assert.Equal([("feature", fill, 3)], Lost(s));
        _repo.Run("branch", "rescue", fill);
        s = await Scan(s); Assert.Equal([("feature", parser, 1)], Lost(s)); Assert.Empty(s.Branches.Single(b => b.Name == "feature").OtherDroppedTips);
    }

    [Fact]
    public async Task Work_that_came_by_a_fast_forward_or_with_the_start_of_the_branch()
    {
        _repo.AddOrigin(); _repo.RunIn(_dir.Path, "clone", "-q", "origin.git", "clone"); var folder = _dir["clone"];
        _repo.RunIn(folder, "worktree", "add", "-q", "-b", "feature", "../wt"); var parser = _repo.CommitIn(_dir["wt"], "Write the parser", ("parser.txt", Text("parser")));
        _repo.RunIn(folder, "merge", "-q", "--ff-only", "feature"); _repo.RunIn(folder, "worktree", "remove", "../wt"); _repo.RunIn(folder, "branch", "-D", "feature"); _repo.RunIn(folder, "reset", "-q", "--hard", "origin/main");
        _repo.RunIn(folder, "switch", "-q", "-c", "agent/try-1"); var lexer = _repo.CommitIn(folder, "Write the lexer", ("lexer.txt", Text("lexer")));
        _repo.RunIn(folder, "switch", "-q", "-c", "agent/try-2"); _repo.RunIn(folder, "branch", "-D", "agent/try-1"); _repo.RunIn(folder, "reset", "-q", "--hard", "main");
        var c = new RepoConfig { Id = "r2", Path = folder };
        var s = await _reader.ResolveMergesAsync(c, await _reader.ReadAsync(c, null, RefreshScope.Everything, _cache, Ct), _cache, Ct);
        Assert.Equal([("agent/try-2", lexer, 1), ("main", parser, 1)], Lost(s));
        Assert.Equal(MergeState.NoCommits, State(s, "agent/try-2"));
    }

    // ---------- a detached HEAD ----------

    [Theory] [InlineData("files")] [InlineData("reftable")]
    public async Task Commits_of_a_detached_HEAD_that_goes_to_a_branch(string format)
    {
        if (format != "files") { _repo = new GitRepo(_dir, format, format: format); _repo.Commit("base", ("a.txt", Text("a"))); }
        string At(string name, params string[] args) => _repo.RunIn(_dir[name], args);
        _repo.Run("branch", "other"); _repo.Run("branch", "third");
        foreach (var n in (string[])["left", "stays", "named", "reused"]) { _repo.Run("worktree", "add", "-q", "--detach", "../" + n, "main"); _repo.CommitIn(_dir[n], "Work of " + n, (n + ".txt", Text(n))); }
        string left = Tip(_dir["left"]), stays = Tip(_dir["stays"]), reused = Tip(_dir["reused"]);
        _repo.Run("switch", "-q", "--detach"); _repo.Commit("Draft", ("main.txt", Text("draft"))); _repo.Run("commit", "-q", "--amend", "-m", "Work in the main folder"); var home = Tip();
        var s = await Scan();
        Assert.Empty(Lost(s)); Assert.Equal([1, 1, 1, 1, 1], s.Worktrees.Select(w => w.UniqueCommits));

        At("left", "switch", "-q", "other"); At("stays", "switch", "-q", "--detach", "main"); At("named", "commit", "-q", "--amend", "-m", "Better name"); At("named", "switch", "-q", "-c", "named"); _repo.Run("switch", "-q", "main");
        // The log of the branch tells about the reset, and the log of the folder about the time before the branch
        At("reused", "switch", "-q", "third"); var third = _repo.CommitIn(_dir["reused"], "Third", ("third.txt", Text("third"))); At("reused", "reset", "-q", "--hard", "HEAD~1");
        (string, string?, int)[] all = [("third", third, 1), ("/", home, 1), ("/left", left, 1), ("/reused", reused, 1), ("/stays", stays, 1)];
        s = await Scan(s, RefreshParts.Worktrees); Assert.Equal(all, Lost(s));                          // the change of a HEAD file asks only for the worktrees
        s = await Scan(s, RefreshParts.Worktrees); Assert.Equal(all, Lost(s));
        Assert.Equal(all, Lost(await Scan(s, RefreshParts.Status))); _repo.CommitIn(_dir["left"], "Goes on", ("next.txt", "1\n")); s = await Scan(s); Assert.Equal(all, Lost(s));
        _reader = Reader(); Assert.Equal(all, Lost(await Scan()));
        // The folder is gone, but its log is still there. "git worktree prune" would delete it.
        Directory.Move(_dir["stays"], _dir["away"]); Assert.Equal(all, Lost(await Scan(s, RefreshParts.Worktrees))); Directory.Move(_dir["away"], _dir["stays"]);
        _repo.Run("cherry-pick", left); _repo.Run("branch", "rescue", stays);
        Assert.Equal([("third", third, 1), ("/", home, 1), ("/reused", reused, 1)], Lost(await Scan(s)));
    }

    /// <summary>An agent that looks at pull requests gets commits of other people, and the remote drops them later.</summary>
    [Fact]
    public async Task Commits_of_other_people_are_no_loss()
    {
        _repo.AddOrigin(); _repo.RunIn(_dir.Path, "clone", "-q", "origin.git", "other"); var other = _dir["other"];
        // Also with the identity of this user, as from another computer
        string Theirs(string file, string to)
        {
            _repo.RunIn(other, "switch", "-q", "--detach", "origin/main"); _repo.CommitIn(other, "Their " + file, (file, Text(file)));
            _repo.RunIn(other, "push", "-q", "--force", "origin", "HEAD:" + to);
            return Tip(other);
        }
        string At(params string[] args) => _repo.RunIn(_dir["review"], args);
        _repo.Run("worktree", "add", "-q", "--detach", "../review", "main");
        Theirs("1.txt", "refs/heads/one"); _repo.Run("fetch", "-q"); _repo.Run("switch", "-q", "one"); _repo.Run("switch", "-q", "main"); At("switch", "-q", "--detach", "origin/one");
        Theirs("2.txt", "refs/pull/2/head"); At("fetch", "-q", "origin", "refs/pull/2/head"); At("checkout", "-q", "FETCH_HEAD");
        Theirs("3.txt", "refs/pull/3/head"); _repo.Run("fetch", "-q", "origin", "refs/pull/3/head:three"); _repo.Run("switch", "-q", "three"); Reset("main"); _repo.Run("switch", "-q", "main");
        Theirs("4.txt", "refs/heads/one"); _repo.Run("fetch", "-q"); _repo.Run("switch", "-q", "one"); Reset("origin/one"); _repo.Run("switch", "-q", "main"); At("switch", "-q", "--detach", "main");
        // A commit that is here only by its id, with another committer
        var tree = _repo.Run("rev-parse", "one^{tree}"); var five = _repo.Run("-c", "user.name=x", "commit-tree", "-p", "main", "-m", "Their 5", tree);
        five = Rewrite(five, "person@example.invalid", "else@example.invalid"); At("checkout", "-q", five); At("checkout", "-q", "main~0");
        Assert.Empty(Lost(await Scan()));
        // The user goes on with the work of somebody else, and that is work of the user
        At("switch", "-q", "--detach", "origin/one"); var mine = _repo.CommitIn(_dir["review"], "Mine", ("mine.txt", Text("mine"))); At("switch", "-q", "--detach", "main");
        Assert.Equal([("/review", mine, 1)], Lost(await Scan()));
    }

    string Rewrite(string commit, string old, string now)
    {
        var file = _repo.Write("../commit", _repo.Run("cat-file", "commit", commit).Replace(old, now) + "\n");
        return _repo.Run("hash-object", "-t", "commit", "-w", file);
    }

    // ---------- the proof ----------

    [Fact]
    public async Task A_title_alone_is_no_proof()
    {
        const string review = "Address review comments", fix = "Fix failing tests";
        Start("one"); var one = _repo.Commit(review, ("validate.txt", Text("validate", 100)), ("limits.txt", Text("limits", 50))); Reset("main"); _repo.Commit(review, ("a.txt", Text("a").Replace("a line 1\n", "a typo\n")));
        Start("three", "main"); string three = ""; foreach (var n in (string[])["1.txt", "2.txt", "3.txt"]) three = _repo.Commit(fix, (n, Text(n))); Reset("main"); _repo.Commit(fix, ("other.txt", "1\n"));
        // The same file, but only a small part of the work
        Start("part", "main"); var part = _repo.Commit(review, ("part.txt", Text("part"))); Reset("main"); _repo.Commit(review, ("part.txt", Text("part", 5)));
        // One file is there again, the other one is not
        Start("large", "main"); var large = _repo.Commit("Both", ("large.txt", Text("large", 60)), ("small.txt", Text("small"))); Reset("main"); _repo.Commit("Both", ("large.txt", Text("large", 60)), ("small.txt", "nothing\n"));
        Start("most", "main"); _repo.Commit(review, ("most.txt", Text("most")), ("version.txt", "Version 1\n")); Reset("main"); _repo.Commit("Another title", ("most.txt", Text("most", 15)), ("version.txt", "Version 2\n"));
        // A script makes two commits in one second, and one of them is taken back
        Start("script", "main"); _repo.Write("s1.txt", Text("s1")); _repo.Run("add", "-A"); _repo.Run("commit", "-q", "-m", "Save", "--date=2026-01-01T00:00:00Z"); _repo.Write("s2.txt", Text("s2")); _repo.Run("add", "-A"); _repo.Run("commit", "-q", "-m", "Save", "--date=2026-01-01T00:00:00Z"); var script = Tip(); Reset("HEAD~1");
        _repo.Run("switch", "-q", "main");
        Assert.Equal([("large", large, 1), ("one", one, 1), ("part", part, 1), ("script", script, 1), ("three", three, 3)], Lost(await Scan()));
    }

    [Fact]
    public async Task The_answer_follows_the_refs()
    {
        Start("feature"); var lost = _repo.Commit("Write the parser", ("parser.txt", Text("parser"))); Reset("main"); _repo.Run("branch", "copy", lost); _repo.Run("switch", "-q", "copy"); _repo.Run("commit", "-q", "--amend", "-m", "A better title");
        _repo.Run("switch", "-q", "main");
        var s = await Scan(); Assert.Empty(Lost(s));
        s = await Scan(s); Assert.Equal(["for-each-ref"], _calls);
        _repo.Commit("next", ("next.txt", "1\n")); s = await Scan(s); Assert.Empty(Lost(s)); Assert.DoesNotContain(_calls, c => c is "commits" or "lines"); // the proof is still there
        _repo.Run("branch", "-D", "copy"); s = await Scan(s); Assert.Equal([("feature", lost, 1)], Lost(s));
        s = await Scan(s); Assert.Equal([("feature", lost, 1)], Lost(s)); Assert.Equal(["for-each-ref"], _calls);
        // The same work again, with other words and one more line
        _repo.Commit("Parse the text", ("parser.txt", Text("parser", 21))); s = await Scan(s); Assert.Empty(Lost(s));
        Reset("HEAD~1"); s = await Scan(s); Assert.Equal(2, Lost(s).Length);
        Assert.Equal([], Lost(await Scan(s)).Except(Lost(s)));
    }

    [Fact]
    public async Task Work_without_new_lines()
    {
        void Picture(string name, byte seed) => File.WriteAllBytes(Path.Combine(_repo.Path, name), [.. Enumerable.Range(0, 500).Select(i => (byte)(i * seed))]);
        Start("picture"); Picture("logo.png", 3); var picture = _repo.Commit("Draw a logo"); Reset("main"); Picture("logo.png", 7); _repo.Commit("Make a logo");
        Start("same-picture", "main"); Picture("logo.png", 9); _repo.Commit("Draw another logo", ("p.txt", Text("p"))); Reset("main"); Picture("logo.png", 9); _repo.Commit("Make another logo", ("p.txt", Text("p", 19)));
        Start("less", "main"); var less = _repo.Commit("Remove the old lines", ("a.txt", Text("a", 2))); Reset("main"); _repo.Commit("Change b", ("b.txt", Text("b", 2)));
        // Nothing to lose
        Start("empty", "main"); _repo.Commit("Start the work"); _repo.Commit("Keep the folder", ("folder/.gitkeep", "")); _repo.Commit("Space", ("a.txt", Text("a") + "\n   \n")); Reset("main");
        Start("undone", "main"); _repo.Commit("Try it", ("try.txt", Text("try"))); _repo.Run("rm", "-q", "try.txt"); _repo.Commit("No, not good"); Reset("main");
        _repo.Run("switch", "-q", "main");
        Assert.Equal([("less", less, 1), ("picture", picture, 1)], Lost(await Scan()));
    }

    [Fact]
    public async Task Merges_that_were_taken_back()
    {
        Start("side"); _repo.Commit("Side", ("a.txt", Text("side")), ("side.txt", Text("own"))); _repo.Run("switch", "-q", "main");
        string Merge(string branch, string conflict)
        {
            Start(branch, "main"); _repo.Commit("Work of " + branch, (conflict, Text(branch)), (branch + ".txt", Text(branch)));
            try { _repo.Run("merge", "-q", "--no-ff", "-m", "Merge side", "side"); } catch (InvalidOperationException) { _repo.Commit("Merge side", (conflict, Text(branch, 10) + Text("solved", 80) + Text("side", 10))); }
            var tip = Tip(); Reset("HEAD~1"); return tip;
        }
        Merge("clean", "b.txt"); var solved = Merge("solved", "a.txt");
        // Only lines of both sides: there is no work in it
        Start("sides", "main"); _repo.Commit("Sides", ("a.txt", Text("sides"))); Assert.Throws<InvalidOperationException>(() => _repo.Run("merge", "-q", "side")); _repo.Commit("Merge side", ("a.txt", Text("sides") + Text("side"))); Reset("HEAD~1");
        _repo.Run("switch", "-q", "main");
        Assert.Equal([("solved", solved, 1)], Lost(await Scan()));
    }

    [Fact]
    public async Task A_proof_that_was_replaced_later()
    {
        Start("small"); var lost = _repo.Commit("Write all of it", ("work.txt", Text("work", 200))); Reset("HEAD~1", "--soft"); _repo.Commit("Commit it again", ("work.txt", Text("work", 200)));
        var s = await Scan(); Assert.Empty(Lost(s));
        _repo.Write("work.txt", "one line\n"); _repo.Run("commit", "-q", "-a", "--amend", "-m", "Only one line"); _repo.Run("switch", "-q", "main");
        Assert.Equal([("small", lost, 1)], Lost(await Scan(s)));
    }

    // ---------- the cost ----------

    [Fact]
    public async Task The_number_of_processes_does_not_grow_with_the_number_of_commits()
    {
        (int, int, int) Count() => (_calls.Count(c => c == "rev-list"), _calls.Count(c => c == "commits"), _calls.Count(c => c == "lines"));
        Start("feature"); _repo.Commit("Start", ("f.txt", Text("f")));
        for (int i = 0; i < 20; i++) _repo.Run("commit", "-q", "--amend", "-m", "Try " + i);
        for (int i = 0; i < 5; i++) { Start("lost-" + i, "main"); _repo.Commit("Lost " + i, (i + ".txt", Text("lost " + i))); Reset("main"); }
        _repo.Run("switch", "-q", "main");
        var s = await Scan(null, RefreshParts.Refs);
        Assert.Equal(5, Lost(s).Length);
        Assert.Equal((1, 1, 2), Count());
        s = await Scan(s, RefreshParts.Refs); Assert.Equal(["for-each-ref"], _calls);
        // An amend of a commit asks one question. The lines of the lost commits are known, and the other side is read again.
        _repo.Run("switch", "-q", "feature"); _repo.Run("commit", "-q", "--amend", "-m", "Try again"); s = await Scan(s, RefreshParts.Refs);
        Assert.Equal((1, 1, 1), Count()); Assert.Equal(5, Lost(s).Length);
    }

    /// <summary>The names of the files do not fit in one command line.</summary>
    [Fact]
    public async Task A_commit_with_very_many_files()
    {
        (string, string)[] Files(string last) => [.. Enumerable.Range(0, 200).Select(i => ($"{new string('n', 110)}{i}.txt", Text("file " + i, 4) + last))];
        Start("again"); _repo.Commit("First try", Files("")); Reset("main"); _repo.Commit("Second try", Files("one more line\n"));
        Start("lost", "main"); var lost = _repo.Commit("All files", Files("")); Reset("main"); _repo.Commit("Nearly all files", Files("")[1..]); var again = _repo.Run("rev-parse", "again"); _repo.Run("branch", "-D", "again");
        _repo.Run("switch", "-q", "main");
        Assert.Equal([("lost", lost, 1), ("/", again, 2)], Lost(await Scan())); Assert.Equal(3, _calls.Count(c => c == "lines"));
    }

    [Fact]
    public async Task Many_amends_are_one_loss()
    {
        Start("feature"); _repo.Commit("Start", ("f.txt", Text("f")));
        for (int i = 0; i < 10; i++) { _repo.Write("f.txt", Text("f" + i)); _repo.Run("commit", "-q", "-a", "--amend", "--reset-author", "-m", "Try " + i); }
        var s = await Scan(); Assert.Empty(Lost(s));
        var tip = Tip(); Reset("main"); Assert.Equal([("feature", tip, 1)], Lost(await Scan(s)));
    }
}
