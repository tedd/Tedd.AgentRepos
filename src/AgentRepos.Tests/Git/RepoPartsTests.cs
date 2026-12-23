using AgentRepos.Core.Git;
using AgentRepos.Core.Model;

namespace AgentRepos.Tests.Git;

public sealed class RepoPartsTests : IDisposable
{
    readonly TestFolder _dir = new();
    readonly MemoryCache _cache = new();
    public void Dispose() => _dir.Dispose();
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    static readonly RefreshScope RefsOnly = new(RefreshParts.Refs);

    Task<RepoSnapshot> Read(GitRepo r, params string[] local) => GitRepo.Reader(_dir).ReadAsync(r.Config(local), null, RefreshScope.Everything, _cache, Ct);

    [Fact]
    public async Task Stashes_with_their_branch()
    {
        var r = new GitRepo(_dir); r.Commit("one", ("a.txt", "1"));
        r.Write("a.txt", "2"); r.Run("stash"); var t1 = r.Now;
        r.Run("switch", "-q", "-c", "feat/x"); r.Write("a.txt", "3"); r.Run("stash", "push", "-q", "-m", "half: done");
        r.Run("checkout", "-q", "--detach"); r.Write("a.txt", "4"); r.Run("stash", "-q");
        var s = (await Read(r)).Stashes;
        Assert.Equal([(0, null), (1, "feat/x"), (2, "main")], s.Select(x => (x.Index, x.Branch)));
        Assert.Equal(("On feat/x: half: done", t1), (s[1].Message, s[2].At));
        Assert.Equal(r.Run("rev-parse", "stash@{2}"), s[2].Oid);
        r.Run("stash", "drop", "-q", "stash@{1}");
        Assert.Equal([null, "main"], (await Read(r)).Stashes.Select(x => x.Branch));
    }

    [Fact]
    public async Task Hidden_snapshots_with_commits_that_nothing_else_has()
    {
        var r = new GitRepo(_dir); var one = r.Commit("one", ("a.txt", "1"));
        r.Run("switch", "-q", "-c", "tmp"); r.Commit("h1", ("h.txt", "1")); var lost = r.Commit("h2", ("h.txt", "2"));
        r.Run("switch", "-q", "main"); r.Run("branch", "-D", "tmp");
        r.Run("update-ref", "refs/codex/snapshots/" + lost, lost);
        r.Run("update-ref", "refs/codex/snapshots/" + one, one);                       // on a branch
        r.Run("update-ref", "refs/codex/turn-diffs/checkpoints/a/b/1/c", "HEAD^{tree}"); // not a commit
        r.Run("update-ref", "refs/codex/archives/a/b", lost);
        r.Run("update-ref", "refs/codex/snapshots/tree", "HEAD^{tree}");
        var s = await Read(r);
        var h = Assert.Single(s.Hidden);
        Assert.Equal(("refs/codex/snapshots/" + lost, lost, "h2", 2), (h.Ref, h.Oid, h.Subject, h.UniqueCommits));
        Assert.Equal(["main"], s.Branches.Select(b => b.Name));
        r.Run("tag", "keep", lost);
        Assert.Empty((await Read(r)).Hidden);
    }

    [Fact]
    public async Task Commits_with_trailers()
    {
        var r = new GitRepo(_dir); r.Commit("one", ("a.txt", "1"));
        r.Run("switch", "-q", "-c", "feat/x");
        var a = r.Commit("first\n\nText.\n\nCo-authored-by: Agent One <one@example.invalid>\nCO-AUTHORED-BY: Agent Two <two@example.invalid>", ("x.txt", "1"));
        var b = r.Commit("second", ("x.txt", "2")); var t = r.Now.AddMinutes(-1);
        r.Run("checkout", "-q", "--detach"); var c = r.Commit("third", ("x.txt", "3"));
        r.Run("switch", "-q", "main"); r.Run("worktree", "add", "-q", "--detach", "../wt", c);
        var reader = GitRepo.Reader(_dir); var s = await Read(r);

        var list = await reader.ReadCommitsAsync(s, b, 10, Ct);
        Assert.Equal([(b, "second", null), (a, "first", "Agent One <one@example.invalid>; Agent Two <two@example.invalid>")], list.Select(x => (x.Oid, x.Subject, x.CoAuthors)));
        Assert.Equal((a, t, "Test Person", "person@example.invalid"), (Assert.Single(list[0].Parents), list[0].CommittedAt, list[0].Author, list[0].AuthorEmail));
        Assert.Equal([b], (await reader.ReadCommitsAsync(s, b, 1, Ct)).Select(x => x.Oid));
        Assert.Empty(await reader.ReadCommitsAsync(s, new string('a', 40), 10, Ct));
        Assert.Equal(new HashSet<string> { a, b, c }, (await reader.ReadOpenCommitsAsync(s, Ct)).Select(x => x.Oid).ToHashSet());
    }

    [Fact]
    public async Task A_refresh_of_one_part_keeps_the_others()
    {
        var r = new GitRepo(_dir); r.Commit("one", ("a.txt", "1"));
        r.Run("worktree", "add", "-q", "-b", "feat/x", "../wt");
        r.Write("new.txt", "1"); r.Write("a.txt", "2"); r.Run("stash", "-q");
        var reader = GitRepo.Reader(_dir, out var git); var calls = new System.Collections.Concurrent.ConcurrentQueue<string>(); git.Started = a => calls.Enqueue(a[0]);
        var first = await reader.ReadAsync(r.Config(), null, RefreshScope.Everything, _cache, Ct);
        Assert.Equal(2, calls.Count(c => c == "status"));
        calls.Clear();

        r.Write("two.txt", "1", _dir["wt"]); r.Write("two.txt", "1");
        var s = await reader.ReadAsync(r.Config(), first, new(RefreshParts.Status, new HashSet<string> { "wt" }), _cache, Ct);
        Assert.Equal(["status"], calls);
        Assert.Equal([1, 1], s.Worktrees.Select(w => w.Work!.Untracked));                          // main was not in the scope
        Assert.Same(first.Worktrees[0].Work, s.Worktrees[0].Work);
        Assert.Equal((first.Branches.Count, 1), (s.Branches.Count, s.Stashes.Count));
        calls.Clear();

        var same = await reader.ReadAsync(r.Config(), s, RefsOnly, _cache, Ct);                     // no ref moved: one process
        Assert.Equal(["for-each-ref"], calls);
        Assert.Equal(s.Branches.Select(b => (b.Name, b.Merge, b.Ahead, b.WorktreeId)), same.Branches.Select(b => (b.Name, b.Merge, b.Ahead, b.WorktreeId)));
        Assert.Same(s.Worktrees[1].Work, same.Worktrees[1].Work);

        var tip = r.CommitIn(_dir["wt"], "x", ("x.txt", "1"));
        var moved = await reader.ReadAsync(r.Config(), same, RefsOnly, _cache, Ct);
        Assert.Equal((tip, 1, MergeState.Checking), (moved.Branches[0].Tip, moved.Branches[0].Ahead, moved.Branches[0].Merge));
        Assert.Equal(tip, moved.Worktrees[1].Head);
    }
}
