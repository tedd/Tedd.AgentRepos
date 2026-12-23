using AgentRepos.Core.Agents.Claude;
using AgentRepos.Core.Model;
using AgentRepos.Core.Tracking;
using static AgentRepos.Tests.Agents.Claude.ClaudeFixture;

namespace AgentRepos.Tests.Agents.Claude;

public sealed class ClaudeDesktopTests : IDisposable
{
    const string RepoKey = "d:/src/app", Tree = Repo + @"\.claude\worktrees\quiet-turing-1a2b3c", TreeKey = "d:/src/app/.claude/worktrees/quiet-turing-1a2b3c", Branch = "claude/quiet-turing-1a2b3c";
    readonly ClaudeFixture _f = new();
    public void Dispose() => _f.Dispose();

    static object Registry(params (string Key, object Entry)[] entries) => new { schemaVersion = 2, worktrees = entries.ToDictionary(e => e.Key, e => e.Entry), originUrls = new { } };
    static object Entry(string? lease, string? last = null, DateTimeOffset? created = null) =>
        new { name = "quiet-turing-1a2b3c", path = Tree, baseRepo = Repo, branch = Branch, sourceBranch = "main", createdAt = Ms(created ?? T), leasedBy = lease, lastLessee = last, originRemote = new { host = "github.com", repo = "me/app" } };
    static object Session(bool archived = false, long? archivedAt = null, string cli = S1, string cwd = Tree, string? title = "Title of the app") => new
    {
        sessionId = "local_a", cliSessionId = cli, cwd, originCwd = Repo, branch = Branch, sourceBranch = "main", title, model = "claude-test", createdAt = Ms(T), lastActivityAt = Ms(T.AddHours(1)), lastFocusedAt = Ms(T.AddHours(1)),
        remoteMcpServersConfig = new[] { new { name = "x", cwd = "wrong", title = "wrong" } }, isArchived = archived, archiveSetAtMs = archivedAt, completedTurns = 3
    };

    [Fact]
    public async Task Title_of_the_app_wins_also_after_the_transcript_repeats_its_own()
    {
        var path = _f.Main(S1, Text(new { type = "custom-title", customTitle = "Transcript title", sessionId = S1 }), Prompt(0, "hello"));
        await _f.Sync();
        Assert.Equal("Transcript title", _f.Conversation(S1).Title);
        _f.AppSession("a", Session(true));
        await _f.Sync();
        Append(path, Text(new { type = "custom-title", customTitle = "Transcript title 2", sessionId = S1 }), Prompt(5, "more"));
        await _f.SyncFile(path);
        var c = _f.Conversation(S1);
        Assert.Equal(("Title of the app", true, Tree, Branch, 2), (c.Title, c.Archived, c.Folder, c.Branch, c.UserMessages));
        _f.AppSession("a", Session(title: "Renamed"));
        await _f.Sync(new(false, [], [_f.Dir["roaming/Claude/claude-code-sessions/a/o/local_a.json"]]));
        Assert.Equal(("Renamed", false), (_f.Conversation(S1).Title, _f.Conversation(S1).Archived));
    }

    [Fact]
    public async Task Better_transcript_titles_win_and_the_last_one_counts()
    {
        _f.Main(S1, Prompt(0, "# First prompt\nmore"), Text(new { type = "agent-name", agentName = "Name" }), Text(new { type = "ai-title", aiTitle = "Generated" }), Text(new { type = "agent-name", agentName = "Name 2" }), Text(new { type = "ai-title", aiTitle = "Generated 2" }));
        _f.Main(S2, Prompt(0, "# First prompt\nmore"));
        await _f.Sync();
        Assert.Equal(("Generated 2", "First prompt"), (_f.Conversation(S1).Title, _f.Conversation(S2).Title));
    }

    [Fact]
    public async Task A_worktree_is_remembered_after_the_app_forgets_it_and_gets_the_deletion_date()
    {
        _f.Main(S1, Prompt(0, "hello", Tree));
        _f.App("git-worktrees.json", Registry(("quiet-turing-1a2b3c", Entry("local_a/wt/folder-0"))));
        _f.AppSession("a", Session());
        await _f.Sync();
        var w = Assert.Single(_f.Store.GetAgentWorktrees());
        Assert.Equal((TreeKey, Branch, "main", RepoKey, T, null), (w.PathKey, w.Branch, w.SourceBranch, w.RepoPathKey, w.CreatedAt!.Value, w.DeletionRisk));
        Assert.Equal(_f.Conversation(S1).Id, w.ConversationId);

        // The app archives the session and drops the entry in the same minute.
        _f.App("git-worktrees.json", Registry());
        _f.AppSession("a", Session(true, Ms(T.AddDays(10))));
        await _f.Sync();
        w = Assert.Single(_f.Store.GetAgentWorktrees());
        Assert.Equal((T, T.AddDays(40)), (w.CreatedAt!.Value, w.DeletionRisk!.Value));

        _f.AppSession("a", Session());
        await _f.Sync();
        Assert.Null(Assert.Single(_f.Store.GetAgentWorktrees()).DeletionRisk);
    }

    [Fact]
    public async Task A_session_file_alone_gives_the_worktree()
    {
        // The registry entry was gone before the first sync.
        _f.App("git-worktrees.json", Registry());
        _f.AppSession("a", Session(true, Ms(T.AddDays(1))));
        await _f.Sync();
        var w = Assert.Single(_f.Store.GetAgentWorktrees());
        Assert.Equal((TreeKey, Branch, RepoKey, T.AddDays(31)), (w.PathKey, w.Branch, w.RepoPathKey, w.DeletionRisk!.Value));
        Assert.Contains(_f.Store.GetBranchLinks(), l => l is { Branch: Branch, Relation: BranchRelation.Created, RepoPathKey: RepoKey });
    }

    [Fact]
    public async Task A_pooled_worktree_keeps_its_last_session_and_has_no_deletion_date()
    {
        _f.App("git-worktrees.json", Registry(("quiet-turing-1a2b3c", Entry(null, "local_a"))));
        _f.AppSession("a", Session(true, Ms(T)));
        await _f.Sync();
        var w = Assert.Single(_f.Store.GetAgentWorktrees());
        Assert.Null(w.DeletionRisk);
        Assert.Equal(_f.Store.FindConversation(AgentIds.Claude, S1), w.ConversationId);
    }

    [Fact]
    public async Task Branches_and_pull_requests_of_a_session()
    {
        object Pull(int n, bool unvouched) => new { prNumber = n, repo = "me/app", url = "https://github.com/me/app/pull/" + n, branch = "b" + n, state = "MERGED", unvouched };
        _f.AppSession("a", new
        {
            sessionId = "local_a", cliSessionId = S1, cwd = Repo, originCwd = Repo, createdAt = Ms(T), lastActivityAt = Ms(T),
            writtenBranches = new[] { "feat/plain", "D:\\Src\\Other\0feat/other" }, workedBranches = new[] { "feat/seen" }, prs = new[] { Pull(1, false), Pull(2, true) }
        });
        await _f.Sync();
        Assert.Equal([("feat/other", "d:/src/other", BranchRelation.Wrote), ("feat/plain", RepoKey, BranchRelation.Wrote), ("feat/seen", RepoKey, BranchRelation.Interacted)],
            _f.Store.GetBranchLinks().OrderBy(l => l.Branch).Select(l => (l.Branch, l.RepoPathKey, l.Relation)));
        var p = Assert.Single(_f.Store.GetPullRequests());
        Assert.Equal((1, "b1", "MERGED"), (p.Number, p.Branch, p.State));
    }

    [Fact]
    public async Task Session_without_transcript_gets_a_note_until_the_transcript_is_there()
    {
        _f.Main(S2, Prompt(0, "other"));
        _f.AppSession("a", Session());
        await _f.Sync();
        var c = _f.Conversation(S1);
        Assert.Equal((DesktopIndex.MissingNote, TokenCoverage.NotRecorded, "Title of the app"), (c.Note, c.Coverage, c.Title));
        Assert.Equal(2, _f.Store.CountConversations(new()));
        long version = _f.Store.Version;
        await _f.Sync();
        Assert.Equal(version, _f.Store.Version);
        var path = _f.Main(S1, Prompt(0, "found"), Answer(1, "yes"));
        await _f.Sync();
        Assert.Equal((null, TokenCoverage.Recorded), (_f.Conversation(S1).Note, _f.Conversation(S1).Coverage));
        // The messages are in the index, so a deleted transcript is no loss.
        File.Delete(path);
        await _f.Sync();
        Assert.Equal((null, 1), (_f.Conversation(S1).Note, _f.Conversation(S1).UserMessages));
    }

    [Fact]
    public async Task Earlier_transcripts_of_a_session_take_its_title()
    {
        _f.Main(S1, Prompt(0, "now"));
        _f.Main(S2, Prompt(0, "before"));
        _f.AppSession("a", new { sessionId = "local_a", cliSessionId = S1, priorCliSessionIds = new[] { S2 }, title = "Long work", cwd = Repo, originCwd = Repo, isArchived = true, createdAt = Ms(T), lastActivityAt = Ms(T) });
        await _f.Sync();
        var c = _f.Conversation(S2);
        Assert.Equal(("Long work", DesktopIndex.PriorNote, true), (c.Title, c.Note, c.Archived));
    }

    [Fact]
    public async Task A_transcript_that_is_continued_later_gets_the_note()
    {
        object Session(string cli, params string[] prior) => new { sessionId = "local_a", cliSessionId = cli, priorCliSessionIds = prior, title = "Long work", cwd = Repo, originCwd = Repo, createdAt = Ms(T), lastActivityAt = Ms(T) };
        _f.Main(S1, Prompt(0, "before"));
        _f.AppSession("a", Session(S1));
        await _f.Sync();
        Assert.Null(_f.Conversation(S1).Note);
        _f.Main(S2, Prompt(9, "now"));
        _f.AppSession("a", Session(S2, S1));
        await _f.Sync();
        Assert.Equal((DesktopIndex.PriorNote, null, "Long work"), (_f.Conversation(S1).Note, _f.Conversation(S2).Note, _f.Conversation(S2).Title));
    }

    [Fact]
    public void The_store_that_was_written_last_is_used()
    {
        var package = _f.Dir["local/Packages/Claude_x/LocalCache/Roaming/Claude"];
        var paths = new AgentRepos.Core.Agents.AgentPaths(_f.Dir["home"], _f.Dir["roaming"], _f.Dir["local"]);
        Assert.Null(DesktopStore.FindFolder(paths));
        Directory.CreateDirectory(Path.Combine(package, DesktopStore.SessionFolder));
        Assert.Equal(package, DesktopStore.FindFolder(paths));
        var normal = _f.Dir["roaming/Claude/claude-code-sessions"];
        Directory.CreateDirectory(normal);
        Directory.SetLastWriteTimeUtc(normal, DateTime.UtcNow.AddMinutes(1));
        Assert.Equal(_f.Dir["roaming/Claude"], DesktopStore.FindFolder(paths));
        Assert.True(DesktopStore.IsRelevant(package, Path.Combine(package, "git-worktrees.json")));
        Assert.False(DesktopStore.IsRelevant(package, Path.Combine(package, "window-state.json")));
    }

    [Fact]
    public async Task Damaged_files_of_the_app_are_skipped()
    {
        _f.Main(S1, Prompt(0, "hello"));
        _f.Dir.Write("roaming/Claude/git-worktrees.json", "{ \"worktrees\": [1,2] }");
        _f.Dir.Write("roaming/Claude/plan-usage-history.json", "{ \"samples\": [ {\"t\":\"x\"}, 5, {\"t\":1,\"u\":{\"other\":3}} ]");
        _f.Dir.Write("roaming/Claude/claude-code-sessions/a/o/local_b.json", "{ \"sessionId\": \"local_b\", ");
        _f.AppSession("c", new { sessionId = 5, cliSessionId = S1, title = "Still read", createdAt = "x", prs = "none", writtenBranches = new object[] { 1, "ok" } });
        await _f.Sync();
        Assert.Equal("Still read", _f.Conversation(S1).Title);
        Assert.Empty(_f.Store.GetAgentTotals(T).Single().Quota);
    }

    // ---------- quota ----------

    static string Refused(string type, DateTimeOffset resets, DateTimeOffset at) => Text(new
    {
        type = "assistant", isApiErrorMessage = true, error = "rate_limit", timestamp = at.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"), uuid = Guid.NewGuid(), cwd = Repo, sessionId = S1,
        message = new { id = "e", model = "<synthetic>", content = new[] { new { type = "text", text = "You have reached your limit" } } }, quotaLimits = new { status = "rejected", resetsAt = resets.ToUnixTimeSeconds(), rateLimitType = type }
    });

    void UsageFile(DateTimeOffset at, int percent) =>
        _f.App("plan-usage-history.json", new { version = 2, samples = new[] { new { t = Ms(at.AddMinutes(-15)), org = "o", u = new { sd = 1 } }, new { t = Ms(at), org = "o", u = new { sd = percent } } } });

    IReadOnlyDictionary<string, QuotaReading> Quota() => _f.Store.GetAgentTotals(DateTimeOffset.UtcNow).Single().Quota.ToDictionary(q => q.Window);

    [Fact]
    public async Task Weekly_reset_is_projected_from_the_last_refused_request()
    {
        var now = DateTimeOffset.UtcNow;
        var last = DateTimeOffset.FromUnixTimeSeconds(now.AddDays(-9).ToUnixTimeSeconds());
        _f.Main(S1, Prompt(0, "x"), Refused("seven_day_overage_included", last, last.AddDays(-1)), Refused("five_hour", now.AddHours(-3), now.AddHours(-5)));
        UsageFile(now.AddMinutes(-10), 82);
        await _f.Sync();
        var q = Quota();
        Assert.Equal((82d, last.AddDays(14), true, false), (q["weekly"].UsedPercent!.Value, q["weekly"].ResetsAt!.Value, q["weekly"].ResetIsEstimated, q["weekly"].LimitReached));
        Assert.False(q["five_hour"].LimitReached);
        Assert.Equal(MessageRole.Notice, _f.Messages(S1)[^1].Role);
    }

    [Fact]
    public async Task A_reset_in_the_future_is_a_fact_and_an_old_sample_is_not_shown()
    {
        var now = DateTimeOffset.UtcNow;
        var reset = DateTimeOffset.FromUnixTimeSeconds(now.AddDays(2).ToUnixTimeSeconds());
        UsageFile(now.AddDays(-6), 97);
        var path = _f.Main(S1, Prompt(0, "x"));
        await _f.Sync();
        Assert.Equal((97d, null), (Quota()["weekly"].UsedPercent, Quota()["weekly"].ResetsAt));
        Append(path, Refused("seven_day", reset, now.AddMinutes(-5)), Refused("five_hour", now.AddHours(1), now.AddMinutes(-4)));
        await _f.SyncFile(path);
        var q = Quota();
        Assert.Equal((null, reset, false, true), (q["weekly"].UsedPercent, q["weekly"].ResetsAt!.Value, q["weekly"].ResetIsEstimated, q["weekly"].LimitReached));
        Assert.True(q["five_hour"].LimitReached);
    }

    static DateTimeOffset Second(DateTimeOffset t) => DateTimeOffset.FromUnixTimeSeconds(t.ToUnixTimeSeconds());

    [Fact]
    public async Task A_limit_of_one_model_has_its_own_window_and_says_nothing_about_the_week()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow, at = Second(now.AddDays(-3)), reset = Second(now.AddDays(3)), sample = Second(now.AddMinutes(-5));
        _f.Main(S1, Prompt(0, "x"), Refused("seven_day_opus", reset, at), Refused("seven_day_sonnet", Second(now.AddDays(-1)), Second(now.AddDays(-4))));
        UsageFile(sample, 12);
        await _f.Sync();
        var q = Quota();
        Assert.Equal((12d, null, false, sample), (q["weekly"].UsedPercent!.Value, q["weekly"].ResetsAt, q["weekly"].LimitReached, q["weekly"].AsOf));
        Assert.Equal(("Weekly, Opus", null, reset, true, at), (q["weekly_opus"].Label, q["weekly_opus"].UsedPercent, q["weekly_opus"].ResetsAt!.Value, q["weekly_opus"].LimitReached, q["weekly_opus"].AsOf));
        Assert.Contains("Opus", q["weekly_opus"].Note);
        Assert.False(q["weekly_sonnet"].LimitReached);
    }

    [Theory]
    [InlineData(12, false)] [InlineData(100, true)]
    public async Task A_newer_figure_of_the_app_decides_if_the_weekly_limit_is_still_reached(int percent, bool reached)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow, reset = Second(now.AddDays(3)), sample = Second(now.AddMinutes(-5));
        var path = _f.Main(S1, Prompt(0, "x"), Refused("seven_day", reset, now.AddDays(-3)));
        await _f.Sync();
        Assert.True(Quota()["weekly"].LimitReached);
        UsageFile(sample, percent);
        await _f.Sync();
        var q = Quota()["weekly"];
        Assert.Equal((percent, reset, false, reached, sample), ((int)q.UsedPercent!.Value, q.ResetsAt!.Value, q.ResetIsEstimated, q.LimitReached, q.AsOf));
        // Refused again after the figure
        Append(path, Refused("seven_day_overage_included", reset, now.AddMinutes(-1)));
        await _f.SyncFile(path);
        Assert.True(Quota()["weekly"].LimitReached);
    }

    [Fact]
    public void The_stored_quota_from_before_the_limits_of_models_is_still_valid()
    {
        var old = ClaudeJson.Parse("""{"WeeklyReset":1000,"WeeklyAt":5}""", ClaudeJson.Default.QuotaState)!;
        Assert.Equal((1000, 5, 0), (old.WeeklyReset, old.WeeklyAt, old.Models.Count));
        var s = old with { Models = old.Models.Add("opus", new(2000, 6)) };
        var read = ClaudeJson.Parse(System.Text.Json.JsonSerializer.Serialize(s, ClaudeJson.Default.QuotaState), ClaudeJson.Default.QuotaState)!;
        Assert.Equal((1000, new(2000, 6)), (read.WeeklyReset, read.Models["opus"]));
    }

    [Theory]
    [InlineData(1000, 500, 1000)] [InlineData(1000, 1000, 605800)] [InlineData(1000, 605799, 605800)] [InlineData(1000, 605800, 1210600)]
    public void Next_weekly_reset(long last, long now, long expected) => Assert.Equal(expected, QuotaTracker.NextWeeklyReset(last, now));
}
