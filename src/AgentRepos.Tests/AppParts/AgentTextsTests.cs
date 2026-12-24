using AgentRepos.AppParts;
using AgentRepos.Core.Engine;
using AgentRepos.Core.Model;
using AgentRepos.Core.Storage;

namespace AgentRepos.Tests.AppParts;

public sealed class AgentTextsTests
{
    static readonly DateTimeOffset Now = DateTimeOffset.Now;

    static QuotaReading Quota(double? used, DateTimeOffset? reset, bool reached = false, DateTimeOffset? asOf = null, bool estimated = false) => new("w", "Week", used, reset, estimated, reached, asOf ?? Now, null);
    static AgentTotals Totals(TokenSum? tokens = null, params QuotaReading[] quota) => new(AgentIds.Claude, 1234, 5, 6, Now.AddHours(-3), tokens ?? new(1000, 0, 0, 1_500_000), new(500, 0, 0, 500), 0, quota);
    static AgentStatus Status(AgentTotals? totals = null, bool found = true, LiveSession[]? live = null, bool syncing = false, SyncProgress? progress = null, string? error = null, DateTimeOffset? lastSync = null) =>
        new(AgentIds.Claude, true, new(found, ""), totals, live ?? [], syncing, progress, error, lastSync);
    static LiveSession Session(bool busy, string? title = "T", string? folder = null) => new(AgentIds.Claude, "s", title, folder, busy, Now);

    [Theory]
    [InlineData(38, 62, "62 % left", false)]
    [InlineData(85, 15, "15 % left", true)]
    [InlineData(100, 0, "0 % left", true)]
    [InlineData(104, 0, "0 % left", true)]
    public void TheQuotaSaysWhatIsLeft(double used, double left, string text, bool low)
    {
        var q = AgentTexts.Quota(Quota(used, Now.AddMinutes(90.5)));
        Assert.Equal((left, text, low, "Resets in 1 h 30 min"), (q.Value, q.Left, q.Low, q.When));
        Assert.StartsWith($"Week\n{used} % used\nReset: ", q.Tip);
    }

    [Fact]
    public void AnUnknownQuotaIsNotZero()
    {
        var q = AgentTexts.Quota(Quota(null, null, asOf: Now.AddHours(-2)));
        Assert.Equal((null, "unknown", false, false, "Reset time not known, read 2 h ago"), (q.Value, q.Left, q.HasValue, q.Low, q.When));
    }

    [Fact]
    public void AReadingFromBeforeTheResetHasNoPercentage()
    {
        var q = AgentTexts.Quota(Quota(80, Now.AddHours(-1).AddMinutes(-1)));
        Assert.Equal((null, "reset 1 h ago", true, "No reading since the reset"), (q.Value, q.Left, q.Expired, q.When));
    }

    [Fact]
    public void AReachedLimitAndAnEstimatedResetAreNamed()
    {
        var q = AgentTexts.Quota(Quota(null, Now.AddMinutes(20.5), reached: true, estimated: true));
        Assert.Equal((0d, "Limit reached", "Resets about in 20 min"), (q.Value, q.Left, q.When));
        Assert.Contains("(estimated from earlier weeks)", q.Tip);
    }

    /// <summary>Without a number and without a limit, a window has nothing to show.</summary>
    [Fact]
    public void AWindowWithoutANumberIsShownOnlyWhileItsLimitIsReached()
    {
        QuotaReading empty = Quota(null, Now.AddHours(1)), reached = Quota(null, Now.AddHours(1), reached: true), over = Quota(null, Now.AddHours(-1), reached: true);
        Assert.Equal([reached], AgentTexts.CurrentQuota(Totals(null, empty, reached, over)));
    }

    [Fact]
    public void OldReadingsAreNotShown()
    {
        QuotaReading today = Quota(1, Now.AddHours(1)), reset = Quota(2, Now.AddHours(-11)), old = Quota(3, Now.AddHours(-13)), noTime = Quota(4, null), noTimeOld = Quota(5, null, asOf: Now.AddDays(-8));
        Assert.Equal([today, reset, noTime], AgentTexts.CurrentQuota(Totals(null, today, reset, old, noTime, noTimeOld)));
        var r = AgentTexts.Read(Status(Totals(null, old)));
        Assert.Equal("Remaining quota: not available", r.Note);
        Assert.StartsWith("The last reading is from ", r.NoteTip);
        Assert.Equal("This agent does not store its limits on this computer.", AgentTexts.Read(Status(Totals())).NoteTip);
    }

    [Fact]
    public void TheNumbersOfAnAgent()
    {
        var n = AgentTexts.Read(Status(Totals())).Numbers!;
        Assert.Equal(("6", "1,234", "1,000", "1.5 M", false), (n.Chats7Days, n.Chats, n.Tokens7Days, n.Tokens, n.NoTokens));
        Assert.Contains("5 subagent runs are not counted as chats", n.Tip);
        n = AgentTexts.Read(Status(Totals(TokenSum.Zero))).Numbers!;
        Assert.True(n.NoTokens);
        Assert.Contains("Claude does not record tokens on this computer", n.Tip);
    }

    [Fact]
    public void TheStateOfAnAgent()
    {
        var r = AgentTexts.Read(Status(Totals(), live: [Session(false, null), Session(true, "Fix it", @"D:\Code\Api")]));
        Assert.Equal(("1 working now", true, "1 working, 1 open and idle\n● Fix it – D:\\Code\\Api\nChat without a title"), (r.State, r.Working, r.StateTip));
        Assert.Equal("2 open sessions, idle", AgentTexts.Read(Status(Totals(), live: [Session(false), Session(false)])).State);
        Assert.Equal("Last active 3 h ago", AgentTexts.Read(Status(Totals())).State);
        Assert.Equal("No activity recorded", AgentTexts.Read(Status()).State);
        Assert.Equal("Not found on this computer", AgentTexts.Read(Status(found: false)).State);
    }

    [Fact]
    public void WithoutNumbersTheCardSaysWhy()
    {
        Assert.Equal("Reading the chats.", AgentTexts.Read(Status()).Note); // the first read did not start yet
        Assert.Equal("Reading the chats.", AgentTexts.Read(Status(syncing: true, lastSync: Now)).Note);
        Assert.Equal("No chats found.", AgentTexts.Read(Status(lastSync: Now)).Note);
        Assert.Null(AgentTexts.Read(Status(found: false)).Note);
        var r = AgentTexts.Read(Status(error: "locked"));
        Assert.Equal((null, "The last read failed: locked"), (r.Note, r.Error));
    }
}
