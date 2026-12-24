using AgentRepos.Core.Agents;
using AgentRepos.Core.Git;
using AgentRepos.Core.Model;
using AgentRepos.Core.Storage;
using AgentRepos.Core.Tracking;

namespace AgentRepos.Tests.Tracking;

public sealed class AttributorTests : IDisposable
{
    const string Main = "D:/src/App", Work = "D:/work/task/App", Other = "D:/src/Other";
    static readonly DateTimeOffset T = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    readonly TestFolder _dir = new();
    readonly IndexStore _s;
    readonly List<CommitInfo> _open = [];
    int _key;

    public AttributorTests() => _s = new IndexStore(_dir["index.db"]);
    public void Dispose() { _s.Dispose(); _dir.Dispose(); }

    // ---------- fixture ----------

    void Add(string agent, Action<ImportBatch> fill) { var b = new ImportBatch(); fill(b); _s.ForAgent(agent).Commit(b); }

    void Run(string agent, string command, DateTimeOffset? start, double? seconds = 1, string? folder = Main, bool? ok = true, string? output = null, string? id = null)
    {
        id ??= agent + "-session";
        Add(agent, b =>
        {
            b.Conversations.Add(new() { SourceId = id, Title = "Title of " + id });
            GitFacts.Add(b, id, "call" + ++_key, command, folder, start, seconds is { } s ? start?.AddSeconds(s) : null, ok, output);
        });
    }

    void Edit(string agent, string path, int count, DateTimeOffset at, string? id = null) => Add(agent, b => b.Paths.Add(new(id ?? agent + "-session", path, PathUse.Edit, at, at, count)));
    void Links(string agent, BranchLink l) => Add(agent, b => b.BranchLinks.Add(l));
    void Registry(string agent, AgentWorktree w) => Add(agent, b => b.Worktrees.Add(w));
    long Id(string agent, string? id = null) => _s.FindConversation(agent, id ?? agent + "-session")!.Value;

    static BranchInfo B(string name, DateTimeOffset? created = null, string? worktree = null, string tip = "0", string? from = null, string[]? former = null, MergeState merge = MergeState.NotMerged, DateSource source = DateSource.Reflog) =>
        new() { Name = name, Tip = tip, Merge = merge, Ahead = 1, CreatedAt = created, CreatedSource = created is null ? DateSource.Unknown : source, CreatedFrom = from, WorktreeId = worktree, FormerNames = former ?? [] };
    static WorktreeInfo W(string path, string? branch = null, DateTimeOffset? created = null, string id = "App", string head = "0") =>
        new() { Id = id, Path = path, Branch = branch, CreatedAt = created, CreatedSource = created is null ? DateSource.Unknown : DateSource.WorktreeFolder, Head = head };
    static WorktreeInfo M(WorkingState? work = null, string? branch = "main") => new() { Id = "", Path = Main, IsMain = true, Branch = branch, Work = work };

    IReadOnlyDictionary<string, ItemAttribution> All(IReadOnlyList<BranchInfo> branches, params WorktreeInfo[] worktrees) => new Attributor().Attribute(new()
    {
        RepoId = "r", Path = Main, State = RepoState.Ok, LocalBranches = ["main"], Branches = branches, Worktrees = worktrees.Any(w => w.IsMain) ? worktrees : [M(), .. worktrees]
    }, _open, _s);

    ItemAttribution One(BranchInfo b, params WorktreeInfo[] worktrees) => All([b], worktrees).GetValueOrDefault(b.Key) ?? ItemAttribution.None;
    ItemAttribution One(WorktreeInfo w, params BranchInfo[] branches) => All(branches, w).GetValueOrDefault(w.Key) ?? ItemAttribution.None;

    static (string?, ClaimLevel?, string) Verdict(ItemAttribution a) => (a.Creator?.Agent, a.Creator?.Level, string.Join(' ', a.Evidence.Where(e => e.IsCreatorEvidence).Select(e => e.Code + ":" + e.Points)));
    static void Same(string? agent, ClaimLevel? level, string evidence, ItemAttribution a) => Assert.Equal((agent, level, evidence), Verdict(a));

    [Fact]
    public void The_place_of_a_hidden_snapshot_tells_its_agent()
    {
        var all = new Attributor().Attribute(new()
        {
            RepoId = "r", Path = Main, State = RepoState.Ok, LocalBranches = ["main"], Branches = [], Worktrees = [M()], Hidden = [new("refs/codex/turn/1", "a", T, "Save", 1), new("refs/other/1", "b", T, "Save", 1)]
        }, _open, _s);
        Same(AgentIds.Codex, ClaimLevel.Probable, "E4:85", all[ItemKeys.Hidden("refs/codex/turn/1")]);
        Assert.False(all.ContainsKey(ItemKeys.Hidden("refs/other/1")));
    }

    // ---------- commands ----------

    [Fact]
    public void Command_that_names_the_branch_at_its_creation_is_certain()
    {
        Run(AgentIds.Claude, "git checkout -b feat/x", T);
        var a = One(B("feat/x", T));
        Same(AgentIds.Claude, ClaimLevel.Certain, "E1:98", a);
        Assert.Equal((Id(AgentIds.Claude), "Title of claude-session", T), (a.Creator!.ConversationId!.Value, a.Creator.ConversationTitle, a.Creator.At));
        Assert.Equal("Claude ran \"git checkout -b feat/x\" when git created this branch.", a.Evidence[0].Text);
        Assert.Null(a.RunnerUp);
        Assert.Equal(T.AddSeconds(1), a.LastAgentActivity);
    }

    [Theory]
    [InlineData(-2, true)] [InlineData(-3, false)] [InlineData(12, true)] [InlineData(13, false)]
    public void Time_window_has_two_seconds_at_both_ends(int offset, bool inside)
    {
        Run(AgentIds.Claude, "git checkout -b feat/x", T, 10);
        Assert.Equal(inside, One(B("feat/x", T.AddSeconds(offset))).Evidence.Any(e => e.Code == "E1"));
    }

    [Theory]
    [InlineData(AgentIds.Codex, 500, true)] [InlineData(AgentIds.Antigravity, 50, true)] [InlineData(AgentIds.Antigravity, 500, false)]
    public void Command_without_an_end_has_a_limit_per_agent(string agent, int offset, bool inside)
    {
        Run(agent, "git checkout -b feat/x", T, null);
        Assert.Equal(inside, One(B("feat/x", T.AddSeconds(offset))).Evidence.Any(e => e.Code == "E1"));
    }

    [Fact]
    public void Same_branch_name_in_another_repository_does_not_mix()
    {
        Run(AgentIds.Codex, "git checkout -b feat/x", T, folder: Other);
        Assert.Empty(All([B("feat/x", T)]));
        Run(AgentIds.Claude, "git checkout -b feat/x", T.AddSeconds(1));
        Same(AgentIds.Claude, ClaimLevel.Certain, "E1:98", One(B("feat/x", T.AddSeconds(1))));
    }

    [Theory]
    [InlineData(null)] [InlineData("D:/src")]
    public void Unknown_folder_or_a_folder_above_the_repository_gives_fewer_points(string? folder)
    {
        Run(AgentIds.Claude, "git checkout -b feat/x", T, folder: folder);
        Same(AgentIds.Claude, ClaimLevel.Probable, "E1:80", One(B("feat/x", T)));
        Same(AgentIds.Claude, ClaimLevel.Possible, "E5:45", One(B("feat/x")));
    }

    [Fact]
    public void Folder_with_a_variable_is_an_unknown_folder()
    {
        Run(AgentIds.Claude, "git -C \"$repo\" checkout -b feat/x", T, folder: Other);
        Same(AgentIds.Claude, ClaimLevel.Probable, "E1:80", One(B("feat/x", T)));
    }

    [Fact]
    public void Successful_command_with_a_late_time_still_made_the_branch()
    {
        // Rows of nested tool calls get the time when the outer call ended.
        Run(AgentIds.Claude, "git checkout -b feat/x", T.AddMinutes(4));
        Same(AgentIds.Claude, ClaimLevel.Probable, "E5:80", One(B("feat/x", T)));
        Run(AgentIds.Claude, "git checkout -b feat/y", T.AddMinutes(4), ok: null);
        Assert.Empty(All([B("feat/y", T)]));
    }

    [Fact]
    public void Command_in_a_worktree_that_is_deleted_now_belongs_to_the_repository()
    {
        Run(AgentIds.Claude, "git worktree add D:/work/gone/App -b one", T.AddHours(-2));
        Run(AgentIds.Claude, "git worktree add D:/work/gone2/App -b two", T.AddHours(-1), folder: "D:/work/gone/App/sub");
        Run(AgentIds.Claude, "git checkout -b feat/x", T, folder: "D:/work/gone2/App");
        Same(AgentIds.Claude, ClaimLevel.Certain, "E1:98", One(B("feat/x", T)));
    }

    [Fact]
    public void Answer_of_git_proves_a_name_that_the_command_has_only_as_a_variable()
    {
        Run(AgentIds.Claude, "for t in a b; do git worktree add -b \"feat/$t\" \"D:/work/$t\"; done", T, 5, output: "Preparing worktree (new branch 'feat/a')\nPreparing worktree (new branch 'feat/b')");
        var a = One(B("feat/a", T.AddSeconds(2)));
        Same(AgentIds.Claude, ClaimLevel.Certain, "E1:98 E2:97", a);
        Assert.Equal("Claude ran a script that creates a branch with this name when git created this branch.", a.Evidence[0].Text);
        // Also when git printed it after a pause
        Same(AgentIds.Claude, ClaimLevel.Certain, "E2:97", One(B("feat/a", T.AddSeconds(-60))));
        // A name that was used again on another day is another branch.
        Assert.Null(One(B("feat/a", T.AddDays(3))).Creator);
    }

    [Fact]
    public void Script_without_a_literal_name_is_a_weaker_hint_and_must_run_in_the_repository()
    {
        Run(AgentIds.Claude, "git checkout -b \"$b\"", T);
        Same(AgentIds.Claude, ClaimLevel.Probable, "E9:60", One(B("feat/x", T)));
        Run(AgentIds.Codex, "git checkout -b \"$b\"", T.AddHours(1), folder: Other);
        Same(AgentIds.Codex, ClaimLevel.Possible, "E13:25", One(B("feat/x", T.AddHours(1))));
    }

    [Fact]
    public void Command_that_names_another_branch_explains_only_that_branch()
    {
        Run(AgentIds.Claude, "git checkout -b feat/y", T);
        Assert.Empty(All([B("feat/x", T)]));
    }

    [Fact]
    public void Many_chance_hits_do_not_add_up()
    {
        for (int i = 0; i < 6; i++) Run(AgentIds.Codex, "git checkout -b \"$b\"", T, folder: Other, id: "session-" + i);
        Same(AgentIds.Codex, ClaimLevel.Possible, "E13:25", One(B("feat/x", T)));
    }

    [Fact]
    public void Failed_or_refused_command_did_not_create_anything()
    {
        // The user refused the command and typed it himself while the agent waited for the answer.
        Run(AgentIds.Claude, "git checkout -b feat/x", T, 60, ok: false);
        Run(AgentIds.Claude, "git worktree add " + Work + " main", T, 60, ok: false);
        Run(AgentIds.Codex, "git checkout -b \"$b\"", T, 60, ok: false);
        Run(AgentIds.Codex, "git worktree add \"$p\" feat/x", T, 60, ok: false);
        Assert.Empty(All([B("feat/x", T.AddSeconds(30), "App"), B("feat/y", T.AddSeconds(30))], W(Work, "feat/x", T.AddSeconds(30))));
        Assert.Empty(All([B("feat/x")]));
        // git printed the name, so this part of the command worked. Something behind it failed.
        Run(AgentIds.Claude, "git checkout -b feat/z && exit 1", T, 60, ok: false, output: "Switched to a new branch 'feat/z'");
        Same(AgentIds.Claude, ClaimLevel.Certain, "E1:98 E2:97", One(B("feat/z", T.AddSeconds(30))));
    }

    [Fact]
    public void Without_a_creation_time_the_first_command_after_the_last_deletion_counts()
    {
        Run(AgentIds.Codex, "git checkout -b feat/x", T);
        Run(AgentIds.Claude, "git checkout -b feat/x", T.AddMinutes(1), ok: false);
        // "not fully merged"
        Run(AgentIds.Claude, "git branch -d feat/x", T.AddMinutes(30), ok: false);
        Same(AgentIds.Codex, ClaimLevel.Probable, "E5:80", One(B("feat/x")));
        Run(AgentIds.Codex, "git branch -D feat/x", T.AddHours(1));
        Run(AgentIds.Claude, "git switch -c feat/x", T.AddHours(2));
        Run(AgentIds.Antigravity, "git checkout -B feat/x", T.AddHours(3));
        Same(AgentIds.Claude, ClaimLevel.Probable, "E5:80", One(B("feat/x")));
    }

    [Fact]
    public void Time_of_first_seen_is_not_a_creation_time()
    {
        Run(AgentIds.Claude, "git checkout -b \"$b\"", T);
        Assert.Empty(All([B("feat/x", T, source: DateSource.FirstSeen), B("feat/y", T, source: DateSource.AgentRecord)]));
    }

    [Fact]
    public void Renamed_branch_is_found_by_its_former_name()
    {
        Run(AgentIds.Claude, "git checkout -b draft", T);
        Same(AgentIds.Claude, ClaimLevel.Certain, "E1:98", One(B("feat/x", T, former: ["draft"])));
        Same(AgentIds.Codex, ClaimLevel.Probable, "E7:65", One(B("feat/x", T, former: ["codex/x"])));
    }

    [Fact]
    public void Chat_wide_times_are_not_the_time_of_a_command()
    {
        // Cursor has only the birth and the last write of the chat.
        Run(AgentIds.Cursor, "git checkout -b feat/x", T.AddDays(-1), 3 * 86400);
        Run(AgentIds.Cursor, "git checkout -b \"$b\"", T.AddDays(-1), 3 * 86400);
        var all = All([B("feat/x", T), B("feat/y", T)]);
        Same(AgentIds.Cursor, ClaimLevel.Probable, "E5:80", all["branch:feat/x"]);
        Assert.False(all.ContainsKey("branch:feat/y"));
    }

    [Fact]
    public void Command_that_works_in_the_background_is_probable()
    {
        Run(AgentIds.Claude, "git checkout -b feat/x", T, 1);
        Same(AgentIds.Claude, ClaimLevel.Probable, "E5:80", One(B("feat/x", T.AddMinutes(5))));
        Assert.Empty(All([B("feat/x", T.AddMinutes(20))]));
    }

    [Fact]
    public void Local_copy_of_a_remote_branch_does_not_make_its_creator()
    {
        const string name = "fix-parser-12345678901234567";
        Run(AgentIds.Claude, "git checkout -b " + name + " origin/" + name, T);
        _open.Add(new("a", [], T.AddDays(-3), T.AddDays(-3), "google-labs-jules[bot]", "", "Fix the parser"));
        var a = One(B(name, T, tip: "a", from: "refs/remotes/origin/" + name));
        Same(AgentIds.Jules, ClaimLevel.Probable, "E6:80 E1:60 E10:60", a);
        Assert.Null(a.RunnerUp);
        Assert.Contains("local copy of a remote branch", a.Evidence.Single(e => e.Code == "E1").Text);
    }

    // ---------- names ----------

    [Theory]
    [InlineData("codex/sync-docs-12345678901234567890", AgentIds.Jules, "E6:80")] [InlineData("codex/sync-docs", AgentIds.Codex, "E7:65")]
    [InlineData("App-fork-20261211-2041-0123abcd", AgentIds.Antigravity, "E6:80")] [InlineData("claude/calm-owl-1a2b3c", AgentIds.Claude, "E7:65")]
    [InlineData("worktree-agent-0123456789abcdef", AgentIds.Claude, "E6:80")] [InlineData("opencode/x", AgentIds.OpenCode, "E7:65")]
    [InlineData("copilot/fix-1", AgentIds.Copilot, "E7:65")] [InlineData("worktree-docs", AgentIds.Claude, "E7:40")]
    public void Name_patterns(string branch, string agent, string evidence)
    {
        var a = One(B(branch));
        Assert.Equal((agent, evidence), (a.Creator!.Agent, Verdict(a).Item3));
    }

    [Fact]
    public void Unknown_is_not_zero_and_not_the_user()
    {
        Assert.Empty(All([B("me/feature", T), B("fix/typo")], W(Work, "fix/typo", T)));
    }

    [Fact]
    public void Weak_evidence_never_becomes_certain()
    {
        Run(AgentIds.Codex, "git worktree add -b \"$b\" \"$p\"", T);
        Edit(AgentIds.Codex, Work + "/a.cs", 9, T.AddMinutes(5));
        Commit("a", T.AddMinutes(6)); Claim(AgentIds.Codex, "a", T.AddMinutes(6));
        var a = One(B("codex/x", T, "App", "a".PadRight(40, '0')), W(Work, "codex/x", T));
        Same(AgentIds.Codex, ClaimLevel.Probable, "E7:65 E8:65 E9:60 E12:40", a);
        Assert.Equal([("a", 89)], Attributor.Judge([("a", 85), ("a", 85), ("a", 80), ("a", 65)]));
        Assert.Equal([("a", 99)], Attributor.Judge([("a", 98), ("a", 97)]));
    }

    [Fact]
    public void Two_agents_within_twenty_points_are_both_shown()
    {
        Run(AgentIds.Claude, "git checkout -b codex/x", null);
        var a = One(B("codex/x"));
        Same(AgentIds.Claude, ClaimLevel.Probable, "E5:80 E7:65", a);
        Assert.Equal((AgentIds.Codex, ClaimLevel.Probable), (a.RunnerUp!.Agent, a.RunnerUp.Level));
        Run(AgentIds.Claude, "git checkout -b codex/y", T);
        Assert.Null(One(B("codex/y", T)).RunnerUp);
    }

    // ---------- worktrees ----------

    [Fact]
    public void Worktree_and_its_new_branch_come_from_the_same_command()
    {
        Run(AgentIds.Claude, "git worktree add " + Work + " -b feat/x main", T, folder: Other);
        var all = All([B("feat/x", T, "App")], W(Work, "feat/x", T.AddSeconds(1)));
        Same(AgentIds.Claude, ClaimLevel.Certain, "E1:98", all["branch:feat/x"]);
        Same(AgentIds.Claude, ClaimLevel.Certain, "E1:98", all["worktree:App"]);
        Assert.Contains("this worktree", all["worktree:App"].Evidence[0].Text);
    }

    [Fact]
    public void Path_with_a_variable_does_not_name_the_folder_where_the_command_ran()
    {
        // The reader stores the working folder as the path in this case.
        Run(AgentIds.Codex, "git worktree add \"$p\" -b other", T, folder: Work);
        Assert.Null(One(W(Work, "feat/x", T)).Evidence.FirstOrDefault(e => e.Code == "E1"));
    }

    [Theory]
    [InlineData("C:/Users/me/.codex/worktrees/1a2b/App", AgentIds.Codex)] [InlineData("D:/src/App/.claude/worktrees/calm-owl", AgentIds.Claude)]
    [InlineData("C:/Users/me/.cursor/worktrees/App/abc", AgentIds.Cursor)] [InlineData("C:/Users/me/.local/share/opencode/worktree/12/app", AgentIds.OpenCode)]
    public void Managed_folders(string path, string agent) => Same(agent, ClaimLevel.Probable, "E4:85", One(W(path, "x", T)));

    [Fact]
    public void Branch_in_a_managed_worktree_depends_on_its_age()
    {
        const string path = "C:/Users/me/.cursor/worktrees/App/abc";
        Same(AgentIds.Cursor, ClaimLevel.Probable, "E4:85", One(B("x", T, "App"), W(path, "x", T)));
        Same(AgentIds.Cursor, ClaimLevel.Probable, "E4:85", One(B("x", null, "App"), W(path, "x", T)));
        Same(AgentIds.Cursor, ClaimLevel.Probable, "E4:65", One(B("x", T.AddDays(1), "App"), W(path, "x", T)));
        // An older branch was only checked out there.
        Assert.Null(One(B("x", T.AddDays(-1), "App"), W(path, "x", T)).Creator);
    }

    [Fact]
    public void Registry_gives_the_first_conversation_and_ignores_an_earlier_worktree_at_the_same_path()
    {
        Registry(AgentIds.Cursor, new(Work, null, null, Main, T.AddDays(-30), "old-chat", "the worktree list of Cursor"));
        Registry(AgentIds.Codex, new(Work, null, null, Main, T.AddSeconds(30), "first-thread", "the worktree list of Codex"));
        Registry(AgentIds.Codex, new(Work, null, null, Main, T.AddDays(2), "second-thread", "the worktree list of Codex"));
        Add(AgentIds.Codex, b => { b.Conversations.Add(new() { SourceId = "first-thread" }); b.Conversations.Add(new() { SourceId = "second-thread" }); });
        var a = One(W(Work, "x", T));
        Same(AgentIds.Codex, ClaimLevel.Certain, "E3:95", a);
        Assert.Equal(Id(AgentIds.Codex, "first-thread"), a.Creator!.ConversationId);
        Assert.Equal("This folder is in the worktree list of Codex.", a.Evidence[0].Text);
    }

    [Fact]
    public void Marks_in_the_git_folder_are_proof()
    {
        Add(AgentIds.Codex, b => b.Conversations.Add(new() { SourceId = "0199-thread", Title = "t" }));
        var a = One(W(Work, "x", T) with { CodexThreadId = "0199-thread" });
        Same(AgentIds.Codex, ClaimLevel.Certain, "E3:95", a);
        Assert.Equal(Id(AgentIds.Codex, "0199-thread"), a.Creator!.ConversationId);
        Same(AgentIds.Claude, ClaimLevel.Certain, "E3:95", One(W(Work, "x", T) with { ClaudeDesktopMark = true }));
    }

    [Theory]
    [InlineData("agent-0123456789abcdef")] [InlineData("0123456789abcdef")]
    public void Subagent_worktree_leads_to_the_main_conversation(string sourceId)
    {
        Add(AgentIds.Claude, b =>
        {
            b.Conversations.Add(new() { SourceId = "parent-session", Title = "Parent" });
            b.Conversations.Add(new() { SourceId = sourceId, ParentSourceId = "parent-session", Kind = ConversationKind.Subagent });
        });
        var all = All([B("worktree-agent-0123456789ab", T, "agent-0123456789ab")], W(Main + "/.claude/worktrees/agent-0123456789ab", "worktree-agent-0123456789ab", T, "agent-0123456789ab"));
        foreach (var a in all.Values) Assert.Equal((ClaimLevel.Certain, "Parent"), (a.Creator!.Level, a.Creator.ConversationTitle));
        Assert.Equal(2, all.Count);
    }

    [Fact]
    public void Agent_with_most_edits_is_probably_the_creator()
    {
        Edit(AgentIds.Codex, Work + "/a.cs", 8, T.AddHours(1));
        Edit(AgentIds.Claude, Work + "/b.cs", 2, T.AddHours(2));
        var a = One(W(Work, "x", T));
        Same(AgentIds.Codex, ClaimLevel.Probable, "E8:65", a);
        Assert.Equal([(AgentIds.Codex, 8), (AgentIds.Claude, 2)], a.Contributors.Select(c => (c.Agent, c.Edits)));
        Assert.Equal(T.AddHours(2), a.LastAgentActivity);
        Assert.Equal("Codex made 8 of the 10 recorded edits in this worktree.", a.Evidence[0].Text);
        Edit(AgentIds.Claude, Work + "/b.cs", 1, T.AddHours(3));
        Assert.Null(One(W(Work, "x", T)).Creator);
    }

    [Fact]
    public void Edits_of_an_earlier_worktree_at_the_same_path_and_of_nested_worktrees_do_not_count()
    {
        Edit(AgentIds.Codex, Work + "/a.cs", 50, T.AddDays(-9));
        Edit(AgentIds.Cursor, Work + "/.claude/worktrees/in/a.cs", 50, T.AddHours(1));
        Edit(AgentIds.Claude, Work + "/a.cs", 1, T.AddHours(1), "new-session");
        var a = All([], W(Work, "x", T), W(Work + "/.claude/worktrees/in", "y", T, "in"))["worktree:App"];
        Same(AgentIds.Claude, ClaimLevel.Probable, "E8:65", a);
        Assert.Single(a.Contributors);
    }

    // ---------- commits ----------

    void Commit(string oid, DateTimeOffset at, string? parent = null, DateTimeOffset? authored = null, string author = "Me", string? co = null) =>
        _open.Add(new(oid.PadRight(40, '0'), parent is null ? [] : [parent.PadRight(40, '0')], authored ?? at, at, author, "", "s", co));
    void Claim(string agent, string oid, DateTimeOffset? at) => Add(agent, b => b.Commits.Add(new(agent + "-session", oid.PadRight(40, '0')[..8], "x", null, at)));
    ItemAttribution Commits(string tip, DateTimeOffset? created = null, params WorktreeInfo[] w) => One(B("x", created, w.Length > 0 ? w[0].Id : null, tip.PadRight(40, '0')), w);

    [Fact]
    public void Commit_that_git_printed_belongs_to_the_agent()
    {
        Commit("a1", T); Commit("a2", T.AddMinutes(1), "a1"); Commit("a3", T.AddMinutes(2), "a2");
        Claim(AgentIds.Claude, "a1", T.AddSeconds(1)); Claim(AgentIds.Claude, "a2", T.AddMinutes(1)); Claim(AgentIds.Codex, "a3", T.AddMinutes(2));
        var a = Commits("a3");
        Same(AgentIds.Claude, ClaimLevel.Possible, "E12:40", a);
        Assert.Equal([(AgentIds.Claude, 2), (AgentIds.Codex, 1)], a.Contributors.Select(c => (c.Agent, c.Commits)));
        Assert.Equal("Claude made 2 of the 3 commits on this branch.", a.Evidence[0].Text);
        Assert.Contains(a.Evidence, e => e is { Code: "COMMIT", Agent: AgentIds.Codex, IsCreatorEvidence: false, Points: 0 });
    }

    [Fact]
    public void Short_hash_of_a_commit_that_was_made_at_another_time_is_a_chance_hit()
    {
        Commit("a1", T); Claim(AgentIds.Claude, "a1", T.AddDays(5));
        Assert.Empty(All([B("x", null, null, "a1".PadRight(40, '0'))]));
    }

    [Fact]
    public void Quiet_commit_is_found_by_time_only_in_this_repository()
    {
        Commit("a1", T);
        Run(AgentIds.Codex, "git commit -qm x", T, folder: Other);
        Run(AgentIds.Codex, "git commit -qm x", T, folder: null);
        Assert.Empty(Commits("a1").Contributors);
        Run(AgentIds.Claude, "git commit -qm x", T);
        Assert.Equal(AgentIds.Claude, Commits("a1").Contributors.Single().Agent);
    }

    [Fact]
    public void Commits_at_the_same_time_in_two_worktrees_go_to_the_right_agent()
    {
        Commit("a1", T); Commit("b1", T);
        Run(AgentIds.Claude, "git commit -qm x", T.AddSeconds(-1), 3, "D:/work/one");
        Run(AgentIds.Codex, "git commit -qm x", T.AddSeconds(-1), 3, "D:/work/two");
        var all = All([B("one", null, "one", "a1".PadRight(40, '0')), B("two", null, "two", "b1".PadRight(40, '0'))],
            W("D:/work/one", "one", null, "one", "a1".PadRight(40, '0')), W("D:/work/two", "two", null, "two", "b1".PadRight(40, '0')));
        Assert.Equal(AgentIds.Claude, all["branch:one"].Contributors.Single().Agent);
        Assert.Equal(AgentIds.Codex, all["branch:two"].Contributors.Single().Agent);
        // Both in the same folder: it is not clear who made it.
        Commit("c1", T.AddHours(1));
        Run(AgentIds.Claude, "git commit -qm x", T.AddHours(1), 3); Run(AgentIds.Codex, "git commit -qm x", T.AddHours(1), 3);
        Assert.Empty(Commits("c1").Contributors);
    }

    [Fact]
    public void Failed_commit_command_did_not_make_the_commit()
    {
        Commit("a1", T);
        Run(AgentIds.Claude, "git commit -qm x", T.AddSeconds(-20), 30, ok: false);
        Assert.Empty(Commits("a1").Contributors);
    }

    [Fact]
    public void Commit_in_another_worktree_is_not_the_work_of_the_agent()
    {
        string a1 = "a1".PadRight(40, '0'), b1 = "b1".PadRight(40, '0');
        Commit("a1", T);
        // The agent commits in "one" at the moment when the user commits in "two" or in the main folder.
        Run(AgentIds.Claude, "git commit -qm x", T.AddSeconds(-1), 3, "D:/work/one");
        WorktreeInfo one = W("D:/work/one", "one", T.AddDays(-9), "one", b1), two = W("D:/work/two", "two", T.AddDays(-9), "two", a1);
        Assert.Empty(All([B("two", null, "two", a1)], one, two).Values.SelectMany(a => a.Contributors));
        Assert.Empty(All([B("two", null, "", a1)], one, M(branch: "two") with { Head = a1 }).Values.SelectMany(a => a.Contributors));
        // The agent changed to another branch since then, and the commit is in no folder now, or in one that is newer than the commit.
        Assert.Equal(AgentIds.Claude, One(B("two", null, null, a1), one).Contributors.Single().Agent);
        Assert.Equal(AgentIds.Claude, All([B("two", null, "two", a1)], one, two with { CreatedAt = T.AddHours(1) })["branch:two"].Contributors.Single().Agent);
        // A branch that starts on the commit of the agent has it too.
        Assert.Equal(AgentIds.Claude, All([B("two", null, "two", a1)], one with { Head = a1 }, two)["branch:two"].Contributors.Single().Agent);
    }

    [Fact]
    public void Commit_command_with_an_unknown_folder_is_not_compared_with_the_folder_of_the_session()
    {
        string a1 = "a1".PadRight(40, '0');
        Commit("a1", T);
        Run(AgentIds.Claude, "git -C \"$wt\" commit -qm x", T.AddSeconds(-1), 3);
        Assert.Equal(AgentIds.Claude, All([B("two", null, "two", a1)], M() with { Head = "m" }, W("D:/work/two", "two", T.AddDays(-9), "two", a1))["branch:two"].Contributors.Single().Agent);
        // A bare repository has no main folder.
        Run(AgentIds.Codex, "git commit -qm x", T.AddHours(1), 3);
        Commit("b1", T.AddHours(1));
        Assert.Single(new Attributor().Attribute(new() { RepoId = "r", Path = Main, State = RepoState.Ok, Branches = [B("x", tip: "b1".PadRight(40, '0'))] }, _open, _s));
    }

    [Fact]
    public void Commit_of_a_deleted_worktree_needs_an_exact_time_when_another_folder_has_it()
    {
        string a1 = "a1".PadRight(40, '0');
        Commit("a1", T);
        Run(AgentIds.Claude, "git worktree add D:/work/gone -b gone", T.AddHours(-2));
        Run(AgentIds.Claude, "git commit -qm x", T.AddMinutes(-5), null, "D:/work/gone");
        ItemAttribution Main() => All([B("x", null, "", a1)], M(branch: "x") with { Head = a1 }).GetValueOrDefault("branch:x") ?? ItemAttribution.None;
        Assert.Empty(Main().Contributors);
        // The user removed the worktree and took the branch into the main folder.
        Run(AgentIds.Claude, "git commit -qm x", T.AddSeconds(-1), 2, "D:/work/gone");
        Assert.Equal(AgentIds.Claude, Main().Contributors.Single().Agent);
    }

    [Fact]
    public void Times_far_apart_are_separate_queries() =>
        Assert.Equal([(0, 3_600_000), (86_400_000, 86_400_000)], CommitOwners.Periods([86_400_000, 0, 3_600_000]));

    [Fact]
    public void New_records_are_used_at_once()
    {
        var a = new Attributor();
        var s = new RepoSnapshot { RepoId = "r", Path = Main, State = RepoState.Ok, Branches = [B("feat/x", T)], Worktrees = [M()] };
        Assert.Empty(a.Attribute(s, [], _s));
        Run(AgentIds.Claude, "git checkout -b feat/x", T);
        Assert.Single(a.Attribute(s, [], _s));
    }

    /// <summary>An index where an agent writes messages all the time. Only the members that these tests need.</summary>
    sealed class BusyStore : IEvidenceStore
    {
        public int Reads;
        public long Records;
        public long Version => ++_version;
        public long RecordsVersion => Records;
        long _version;
        public IReadOnlyList<GitActionRow> GetRefActions() { Reads++; return []; }
        public IReadOnlyList<AgentWorktreeRow> GetAgentWorktrees() { Reads++; return []; }
        public IReadOnlyList<BranchLinkRow> GetBranchLinks() { Reads++; return []; }
        public IReadOnlyList<GitActionRow> GetCommitActions(DateTimeOffset from, DateTimeOffset to) => [];
        public IReadOnlyList<PathUseRow> GetEdits(string folderKey, IReadOnlyList<string> exceptUnder) => [];
        public IReadOnlyList<PathUseRow> GetSessions(string folderKey, IReadOnlyList<string> exceptUnder) => [];
        public IReadOnlyDictionary<string, (string Agent, long ConversationId, DateTimeOffset? At)> GetLastEditors(IReadOnlyCollection<string> fileKeys) => new Dictionary<string, (string, long, DateTimeOffset?)>();
        public IReadOnlyList<CommitClaimRow> GetCommitClaims(IReadOnlyCollection<string> oids) => [];
        public IReadOnlyList<PullRequestRow> GetPullRequests() => [];
        public string? GetConversationTitle(long conversationId) => null;
        public long? FindConversation(string agent, string sourceIdPrefix) => null;
    }

    [Fact]
    public void Records_are_read_again_only_when_one_of_them_changed()
    {
        var a = new Attributor();
        var store = new BusyStore();
        var s = new RepoSnapshot { RepoId = "r", Path = Main, State = RepoState.Ok, Branches = [B("feat/x", T)], Worktrees = [M()] };
        for (int i = 0; i < 5; i++) a.Attribute(s, [], store);
        Assert.Equal(3, store.Reads);
        store.Records++;
        a.Attribute(s, [], store);
        Assert.Equal(6, store.Reads);
    }

    [Fact]
    public void Rebased_commit_is_found_by_the_author_time()
    {
        Commit("a1", T.AddDays(2), authored: T);
        Run(AgentIds.Claude, "git commit -qm x", T);
        Assert.Equal(1, Commits("a1").Contributors.Single().Commits);
    }

    [Fact]
    public void Commits_before_the_branch_started_do_not_tell_its_creator()
    {
        Commit("a1", T); Commit("a2", T.AddDays(2), "a1");
        Claim(AgentIds.Codex, "a1", T);
        var a = Commits("a2", T.AddDays(1));
        Assert.Null(a.Creator);
        Assert.Equal(AgentIds.Codex, a.Contributors.Single().Agent);
    }

    [Theory]
    [InlineData("Claude <noreply@anthropic.com>", AgentIds.Claude)] [InlineData("Co-authored-by: Cursor <agent@cursor.com>", AgentIds.Cursor)]
    [InlineData("Claude Example <claude@example.com>", null)] [InlineData("Ann <ann@example.com>; google-labs-jules[bot] <x@example.com>", AgentIds.Jules)] [InlineData(null, null)]
    public void Trailers(string? text, string? agent) => Assert.Equal(agent, CommitOwners.AgentOfTrailer(text));

    [Fact]
    public void Evidence_has_no_mail_address()
    {
        Commit("a1", T, author: "Cursor Agent", co: "Cursor <agent@cursor.com>");
        var a = Commits("a1");
        Same(AgentIds.Cursor, ClaimLevel.Probable, "E10:60", a);
        Assert.DoesNotContain(a.Evidence, e => e.Text.Contains('@'));
    }

    // ---------- links, main folder, texts ----------

    [Fact]
    public void Session_on_a_branch_is_work_but_not_creation()
    {
        Links(AgentIds.Codex, new("codex-session", "feat/x", Main, BranchRelation.StartedOn, T.AddHours(1)));
        Links(AgentIds.Claude, new("claude-session", "feat/x", Other, BranchRelation.StartedOn, T.AddHours(1)));
        Links(AgentIds.Cursor, new("cursor-session", "feat/x", Main, BranchRelation.Interacted, T.AddDays(-20)));
        var a = One(B("feat/x", T));
        Assert.Null(a.Creator);
        Assert.Equal((AgentIds.Codex, 0, 0), a.Contributors.Select(c => (c.Agent, c.Commits, c.Edits)).Single());
        Assert.Equal("Codex had a session on this branch.", a.Evidence.Single().Text);
        Assert.Null(a.LastAgentActivity);
    }

    [Fact]
    public void Created_link_is_proof_only_with_the_repository()
    {
        Links(AgentIds.Claude, new("claude-session", "feat/x", Main, BranchRelation.Created, T));
        Same(AgentIds.Claude, ClaimLevel.Certain, "E3:95", One(B("feat/x", T)));
        Links(AgentIds.Codex, new("codex-session", "feat/y", null, BranchRelation.Created, T));
        Same(AgentIds.Codex, ClaimLevel.Possible, "E3:45", One(B("feat/y", T)));
        Links(AgentIds.Codex, new("codex-session", "feat/z", Other, BranchRelation.Created, T));
        Assert.Empty(All([B("feat/z", T)]));
    }

    [Fact]
    public void Local_branches_have_no_creator()
    {
        Run(AgentIds.Claude, "git checkout -b main", T); Run(AgentIds.Claude, "git checkout -b deploy/test", T);
        Assert.Empty(All([B("main", T, merge: MergeState.Integration), B("deploy/test", T)]));
    }

    [Fact]
    public void Main_checkout_has_workers_for_its_changed_files_but_no_creator()
    {
        var work = new WorkingState
        {
            Modified = 4, Total = 4,
            Files = [new("src/a.cs", 'M', T.AddHours(2)), new("src/B.cs", 'M', T.AddHours(2)), new("old.cs", 'M', T.AddDays(8)), new("near.cs", '?', T.AddMinutes(-60))]
        };
        Edit(AgentIds.Claude, Main + "/src/a.cs", 7, T.AddHours(2)); Edit(AgentIds.Codex, Main + "/src/a.cs", 1, T.AddHours(1));
        Edit(AgentIds.Codex, Main + "/src/b.cs", 1, T.AddHours(1));
        // This edit is older than the last commit and the file changed much later: probably committed, then changed by somebody else.
        Edit(AgentIds.Cursor, Main + "/old.cs", 1, T.AddDays(-3));
        Edit(AgentIds.Claude, Main + "/near.cs", 1, T.AddMinutes(-61));
        var a = All([B("main", null, "", merge: MergeState.Integration) with { TipDate = T }], M(work))["worktree:"];
        Assert.Null(a.Creator);
        Assert.Equal([(AgentIds.Claude, 2), (AgentIds.Codex, 1)], a.Contributors.Select(c => (c.Agent, c.Edits)));
        Assert.Contains(a.Evidence, e => e.Text == "Claude was the last agent that edited 2 of the 4 changed files.");
        Assert.False(All([], M(new() { Total = 1, Files = [new("c.cs", 'M', T)] })).ContainsKey("worktree:"));
    }

    [Theory]
    [InlineData("git -C \"D:/my branch/x\" -c http.extraheader=\"AUTHORIZATION: basic abc\" checkout -b feat/x", "git checkout -b feat/x")]
    [InlineData("git --no-pager worktree add \"D:/a b/c\" -b x", "git worktree add 'D:/a b/c' -b x")]
    [InlineData("git branch x https://me:secret@example.com/r", "git branch x https://example.com/r")]
    [InlineData("git switch -c x", "git switch -c x")] [InlineData("git', ['worktree','add','x", "git worktree','add','x")]
    public void Command_is_shown_without_options_and_passwords(string command, string expected) => Assert.Equal(expected, Attributor.ShortCommand(command));

    [Fact]
    public void Repository_that_was_not_read_gives_nothing() =>
        Assert.Empty(new Attributor().Attribute(new() { RepoId = "r", Path = Main, State = RepoState.Missing, Branches = [B("codex/x")] }, [], _s));
}
