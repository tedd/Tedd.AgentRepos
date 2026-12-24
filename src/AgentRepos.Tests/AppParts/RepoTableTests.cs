using AgentRepos.AppParts;
using AgentRepos.Core.Model;
using AgentRepos.Core.Tracking;

namespace AgentRepos.Tests.AppParts;

public sealed class RepoTableTests
{
    static readonly DateTimeOffset Now = DateTimeOffset.Now;
    static readonly Dictionary<string, (int Count, DateTimeOffset? Last)> NoChats = [];

    static RepoView View(string name, WorktreeInfo[]? folders = null, BranchInfo[]? branches = null, RepoState state = RepoState.Ok, Dictionary<string, ItemAttribution>? made = null) =>
        new(new() { Id = name, Path = @"D:\Code\" + name }, new() { RepoId = name, Path = @"D:\Code\" + name, CommonDir = "x", State = state, Worktrees = folders ?? [], Branches = branches ?? [] }, made ?? []);
    static WorktreeInfo Folder(string id, int? files, string? error = null, WorktreeMissing missing = WorktreeMissing.None) =>
        new() { Id = id, Path = id, IsMain = id == "", Branch = id, Exists = missing == WorktreeMissing.None, Missing = missing, StatusError = error, Work = files is { } n ? new() { Total = n, ReadAt = Now } : null };
    static BranchInfo Branch(string name, MergeState merge = MergeState.NotMerged, int unpushed = 0, DateTimeOffset? at = null) => new() { Name = name, Tip = "1", Merge = merge, Unpushed = unpushed, TipDate = at };
    static RepoFacts Read(RepoView v, int risk = 0) => RepoTable.Read(v, NoChats, AgentIds.Trackable, risk);
    static string Names(IEnumerable<RepoFacts> l) => string.Join(" ", l.Select(r => r.View.Config.DisplayName));

    [Fact]
    public void AFolderThatIsNotReadIsUnknownAndNotClean()
    {
        var r = Read(View("a", [Folder("", 0), Folder("dirty", 3), Folder("unread", null), Folder("old", 2, "denied"), Folder("away", null, missing: WorktreeMissing.NotReachable), Folder("deleted", null, missing: WorktreeMissing.Deleted)]));
        Assert.Equal((5, 2, 5, 3), (r.Worktrees, r.DirtyFolders, r.Files, r.Unknown));
        var tip = r.DirtyTip.Split('\n');
        Assert.Equal(["Uncommitted work", "dirty: 3 files", "unread: Not read yet"], tip[..3]);
        Assert.StartsWith("old: The files cannot be read: denied.", tip[3]);
        Assert.StartsWith("away: The drive is not there now.", tip[4]);
        Assert.Equal(5, tip.Length);
    }

    [Fact]
    public void ALongTooltipIsCut()
    {
        var tip = Read(View("a", [Folder("", 1), .. Enumerable.Range(1, 9).Select(i => Folder("w" + i, i))])).DirtyTip.Split('\n');
        Assert.Equal(10, tip.Length);
        Assert.Equal(("Main folder: 1 file", "and 2 more"), (tip[1], tip[^1]));
    }

    [Fact]
    public void OnlyWorkOutsideTheLocalBranchesCounts()
    {
        var r = Read(View("a", branches: [Branch("main", MergeState.Integration, 4), Branch("done", MergeState.MergedBySquash, 2), Branch("pushed"), Branch("only-here", unpushed: 1), Branch("new", MergeState.Checking)]));
        Assert.Equal((5, 3, 1), (r.Branches, r.Open, r.Unpushed));
    }

    [Fact]
    public void AnAgentIsShownForItsChatsAndForItsBranches()
    {
        static ItemAttribution By(string agent, ClaimLevel level = ClaimLevel.Certain) => new() { Creator = new(agent, level, null, null, null) };
        var v = View("a", branches: [Branch("1"), Branch("2"), Branch("3"), Branch("4")],
            made: new() { ["branch:1"] = By(AgentIds.Codex), ["branch:2"] = By(AgentIds.Codex), ["branch:3"] = By(AgentIds.Jules), ["branch:4"] = By(AgentIds.Cursor, ClaimLevel.Possible) });
        var r = RepoTable.Read(v, new Dictionary<string, (int Count, DateTimeOffset? Last)> { [AgentIds.Claude] = (2, Now), [AgentIds.Antigravity] = (1, Now) }, [AgentIds.Claude, AgentIds.Codex, AgentIds.Cursor], 0);
        // Antigravity is switched off, and the claim for Cursor is too weak.
        Assert.Equal([new(AgentIds.Claude, "Claude\n2 chats, last just now"), new(AgentIds.Codex, "Codex\nNo chats\nCreated 2 branches that exist now"), new(AgentIds.Jules, "Jules\nNo chats\nCreated 1 branch that exists now")], r.Agents);
        Assert.Equal(Now, r.Last);
    }

    [Fact]
    public void TheStartOrderIsRiskThenLastWork()
    {
        RepoFacts[] all = [Read(View("quiet")), Read(View("old", branches: [Branch("b", at: Now.AddDays(-9))])), Read(View("new", branches: [Branch("b", at: Now)])), Read(View("risk"), 2)];
        Assert.Equal("risk new old quiet", Names(RepoTable.Select(all, "", RepoTable.StartOrder, true)));
        Assert.Equal("new old quiet risk", Names(RepoTable.Select(all, "", "name", false)));
        Assert.Equal("new old", Names(RepoTable.Select(all, "", "last", true).Take(2)));
    }

    [Fact]
    public void UnknownFilesComeBeforeCleanOnes()
    {
        RepoFacts[] all = [Read(View("clean", [Folder("", 0)])), Read(View("unknown", [Folder("", null)])), Read(View("dirty", [Folder("", 1)]))];
        Assert.Equal("dirty unknown clean", Names(RepoTable.Select(all, "", "dirty", true)));
    }

    [Theory]
    [InlineData("", "Api Web")]
    [InlineData("API", "Api")]
    [InlineData(@"code\w", "Web")]
    [InlineData("nothing", "")]
    public void TheFilterReadsNameAndPath(string filter, string found) => Assert.Equal(found, Names(RepoTable.Select([Read(View("Web")), Read(View("Api"))], filter, "name", false)));

    [Fact]
    public void TheThirdClickGoesBackToTheStartOrder()
    {
        var s = RepoTable.Click("open", RepoTable.StartOrder, true);
        Assert.Equal(("open", true), s);
        s = RepoTable.Click("open", s.Sort, s.Down);
        Assert.Equal(("open", false), s);
        Assert.Equal((RepoTable.StartOrder, true), RepoTable.Click("open", s.Sort, s.Down));
        Assert.Equal(("name", false), RepoTable.Click("name", s.Sort, s.Down)); // names start with A
        Assert.Equal(("name", true), RepoTable.Click("name", "name", false));
        Assert.Equal((RepoTable.StartOrder, true), RepoTable.Click("name", "name", true));
    }

    [Fact]
    public void TheRiskTileNamesWhatIsNotKnown()
    {
        static TodoItem Item(string repo, TodoKind kind = TodoKind.BranchUnpushed, Urgency u = Urgency.AtRisk, TodoState s = TodoState.Open) =>
            new() { RepoId = repo, RepoName = repo, ItemKey = "k", Kind = kind, Urgency = u, Title = "", Why = "", Fingerprint = "", State = s };
        Assert.Equal((0, "Nothing needs your attention now"), RepoTable.Risk([Item("a", u: Urgency.NotMerged)], null, null));
        Assert.Equal((0, "Nothing needs your attention now. 1 item is done or snoozed"), RepoTable.Risk([Item("a", s: TodoState.Done)], null, null));
        Assert.Equal((0, "2 repositories are not read yet"), RepoTable.Risk([], "2 repositories are not read yet", null));
        Assert.Equal((2, "Only on this computer, in 1 repository"), RepoTable.Risk([Item("a"), Item("a")], null, null));
        Assert.Equal((2, "Only on this computer or cannot be checked, in 2 repositories. Gap."), RepoTable.Risk([Item("a"), Item("b", TodoKind.StatusUnknown)], "Gap.", "Gap."));
    }

    [Fact]
    public void ListsWithEqualItemsAreEqual()
    {
        Assert.Equal<object>(new EqualList<int>([1, 2]), new EqualList<int>([1, 2]));
        Assert.NotEqual<object>(new EqualList<int>([1, 2]), new EqualList<int>([2, 1]));
    }
}
