using AgentRepos.Core.Engine;
using AgentRepos.Core.Model;
using AgentRepos.Core.Storage;
using AgentRepos.Core.Tracking;

namespace AgentRepos.Tests.Engine;

public class RefMemoryKeeperTests
{
    static readonly DateTimeOffset T = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    static RepoSnapshot Snap(params (string Name, DateTimeOffset? At)[] b) => new() { RepoId = "r", Path = "D:/r", State = RepoState.Ok, Branches = [.. b.Select(x => new BranchInfo { Name = x.Name, Tip = "t", CreatedAt = x.At, CreatedSource = x.At is null ? DateSource.Unknown : DateSource.Reflog })] };

    [Fact]
    public void The_first_scan_does_not_invent_dates_and_later_scans_know_when_an_item_appeared()
    {
        var m = new Dictionary<string, RefMemory>();
        Assert.Null(RefMemoryKeeper.Apply(Snap(("old", null)), m, true, T).Snapshot.Branches[0].CreatedAt);
        var s = RefMemoryKeeper.Apply(Snap(("old", null), ("new", null)), m, false, T.AddHours(1)).Snapshot;
        Assert.Null(s.Branches[0].CreatedAt);
        Assert.Equal(T.AddHours(1), s.Branches[1].CreatedAt);
        Assert.Equal(DateSource.FirstSeen, s.Branches[1].CreatedSource);
    }

    [Fact]
    public void The_date_survives_when_git_forgets_it()
    {
        var m = new Dictionary<string, RefMemory>();
        RefMemoryKeeper.Apply(Snap(("a", T.AddDays(-3))), m, true, T);
        var b = RefMemoryKeeper.Apply(Snap(("a", null)), m, false, T.AddDays(100)).Snapshot.Branches[0];
        Assert.Equal((T.AddDays(-3), DateSource.Reflog), (b.CreatedAt, b.CreatedSource));
    }

    [Fact]
    public void A_deleted_name_that_comes_back_is_a_new_item()
    {
        var m = new Dictionary<string, RefMemory>();
        RefMemoryKeeper.Apply(Snap(("a", T)), m, true, T);
        RefMemoryKeeper.Apply(Snap(), m, false, T.AddHours(1));
        Assert.NotNull(m["branch:a"].GoneAt);
        var b = RefMemoryKeeper.Apply(Snap(("a", T.AddHours(2))), m, false, T.AddHours(3)).Snapshot.Branches[0];
        Assert.Equal(T.AddHours(2), b.CreatedAt);
        Assert.Null(m["branch:a"].GoneAt);
    }

    [Fact]
    public void Unchanged_items_are_not_written_again()
    {
        var m = new Dictionary<string, RefMemory>();
        Assert.Single(RefMemoryKeeper.Apply(Snap(("a", T)), m, true, T).Changed);
        Assert.Empty(RefMemoryKeeper.Apply(Snap(("a", T)), m, false, T.AddHours(1)).Changed);
    }

    [Fact]
    public void The_record_of_an_agent_fills_a_missing_date_but_a_weak_guess_does_not()
    {
        ItemAttribution By(ClaimLevel l) => new() { Creator = new(AgentIds.Codex, l, T.AddDays(-9), null, null) };
        var s = RefMemoryKeeper.UseAgentDates(Snap(("a", null), ("b", null), ("c", T)), new Dictionary<string, ItemAttribution> { ["branch:a"] = By(ClaimLevel.Certain), ["branch:b"] = By(ClaimLevel.Possible), ["branch:c"] = By(ClaimLevel.Certain) });
        Assert.Equal(T.AddDays(-9), s.Branches[0].CreatedAt);
        Assert.Equal(DateSource.AgentRecord, s.Branches[0].CreatedSource);
        Assert.Null(s.Branches[1].CreatedAt);
        Assert.Equal(T, s.Branches[2].CreatedAt);
    }
}
