using AgentRepos.Core.Git;
using AgentRepos.Core.Model;
using AgentRepos.Core.Storage;
using AgentRepos.Core.Tracking;
using Microsoft.Data.Sqlite;

namespace AgentRepos.Tests.Storage;

public sealed class MergeCacheTests : IDisposable
{
    const string Repo = "d:/src/app/.git", Main = Repo + "|main";
    static readonly MergeVerdict Merged = new(MergeState.MergedBySquash, "c", null), Open = new(MergeState.NotMerged, null, false), OpenWithBasis = Open with { Basis = "files" };
    readonly TestFolder _dir = new();
    readonly IndexStore _s;
    readonly IMergeCache _m;
    public MergeCacheTests() => _m = _s = new IndexStore(_dir["index.db"]);
    public void Dispose() { _s.Dispose(); _dir.Dispose(); }

    /// <summary>Later calls get a later time.</summary>
    void Set(string key, string tip, string baseTip, MergeVerdict v) { _m.Set(key, tip, baseTip, v); Thread.Sleep(2); }

    List<string> Rows()
    {
        using var c = new SqliteConnection("Pooling=False;Data Source=" + _s.FilePath);
        c.Open();
        using var k = c.CreateCommand();
        // Collation: bytes, so "|" comes after the letters
        k.CommandText = "SELECT repo_key||' '||tip||' '||base FROM merge_verdict ORDER BY 1";
        using var r = k.ExecuteReader();
        var l = new List<string>();
        while (r.Read()) l.Add(r.GetString(0).Replace(Repo, "R"));
        return l;
    }

    [Theory]
    [InlineData(Main)] [InlineData(Repo)]
    public void Old_verdicts_are_removed_and_the_ones_that_still_count_stay(string key)
    {
        Set(Main, "gone", "b3", Merged);
        Set(Main, "squashed", "b1", Merged);
        Set(Main, "squashed", "b2", Merged);
        Set(Main, "squashed", "b3", Open);
        Set(Main, "open", "b1", OpenWithBasis);
        Set(Main, "open", "b2", OpenWithBasis);
        Set(Main, "open", "b3", Open);
        // main and origin/main are at different commits: both are present
        Set(Main, "open", "o3", Open);
        _m.Prune(key, ["squashed", "open", "new"], ["b3", "o3"]);
        Assert.Equal(["R|main open b2", "R|main open b3", "R|main open o3", "R|main squashed b2", "R|main squashed b3"], Rows());
        Assert.Equal(MergeState.MergedBySquash, _m.GetMergedBefore(Main, "squashed")!.State);
        Assert.Equal(("b2", OpenWithBasis), _m.GetOpenBefore(Main, "open"));
    }

    [Fact]
    public void Commits_on_the_local_branch_do_not_add_rows_for_ever()
    {
        string[] tips = [.. Enumerable.Range(0, 6).Select(i => "t" + i)];
        for (int commit = 0; commit < 5; commit++)
        {
            foreach (var t in tips) Set(Main, t, "b" + commit, t is "t0" or "t1" or "t2" ? Merged : OpenWithBasis);
            _m.Prune(Main, tips, ["b" + commit]);
            Assert.Equal(6, Rows().Count);
        }
    }

    [Theory]
    [InlineData(Main)] [InlineData(Repo)]
    public void Pruning_does_not_touch_a_repository_or_branch_whose_name_starts_the_same(string key)
    {
        string[] others = ["d:/src/app/.git2|main", "d:/src/app|main", "d:/src/app/.git/modules/x|main"];
        foreach (var k in (string[])[Main, .. others]) Set(k, "gone", "b", Merged);
        Set(Repo + "|main2", "gone", "b", Merged);
        _m.Prune(key, [], []);
        Assert.Equal(key == Main ? 4 : 3, Rows().Count);
        Assert.All(others, k => Assert.NotNull(_m.Get(k, "gone", "b")));
    }

    [Fact]
    public void Open_verdict_before_needs_a_basis_and_the_state_not_merged()
    {
        Assert.Null(_m.GetOpenBefore(Main, "t"));
        Set(Main, "t", "b1", OpenWithBasis);
        Set(Main, "t", "b2", OpenWithBasis with { Conflicts = true });
        Set(Main, "t", "b3", Open);
        Set(Main, "t", "b4", new(MergeState.Unrelated, null, null, "x"));
        Assert.Equal(("b2", OpenWithBasis with { Conflicts = true }), _m.GetOpenBefore(Main, "t"));
        Assert.Null(_m.GetOpenBefore(Main, "t2"));
        Assert.Null(_m.GetOpenBefore(Main + "2", "t"));
    }

    [Fact]
    public void A_removed_repository_leaves_no_verdicts_and_another_one_keeps_its_own()
    {
        foreach (var k in (string[])[Main, Repo + "|a|b", Repo + "|zz", "d:/src/app/.git2|main", "d:/src/app/.gi|main", "d:/src/app|main"]) Set(k, "t", "b", Merged);
        _s.ForgetRepo("id");
        Assert.Equal(6, Rows().Count);
        _s.ForgetRepo("id", Repo);
        Assert.Equal(["R2|main t b", "d:/src/app/.gi|main t b", "d:/src/app|main t b"], Rows());
    }

    [Fact]
    public void Many_marks_are_written_together()
    {
        var mark = new TodoMark("f", TodoState.Done, null);
        _s.SetTodoMarks([.. Enumerable.Range(0, 50).Select(i => ("r", "k" + i, (TodoMark?)mark))]);
        Assert.Equal(50, _s.GetTodoMarks().Count);
        _s.SetTodoMarks([("r", "k0", null), ("r", "k1", mark with { State = TodoState.Open }), ("r", "k2", mark with { State = TodoState.Snoozed, SnoozedUntil = DateTimeOffset.FromUnixTimeMilliseconds(5) })]);
        var all = _s.GetTodoMarks();
        Assert.Equal((48, DateTimeOffset.FromUnixTimeMilliseconds(5)), (all.Count, all["r|k2"].SnoozedUntil));
    }
}
