using AgentRepos.Core;
using AgentRepos.Core.Agents;
using AgentRepos.Core.Git;
using AgentRepos.Core.Model;
using AgentRepos.Core.Storage;
using AgentRepos.Core.Tracking;

namespace AgentRepos.Tests.Storage;

public sealed class IndexStoreTests : IDisposable
{
    static readonly DateTimeOffset T = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    readonly TestFolder _dir = new();
    readonly IndexStore _s;
    public IndexStoreTests() => _s = new IndexStore(_dir["index.db"]);
    public void Dispose() { _s.Dispose(); _dir.Dispose(); }

    void Commit(string agent, Action<ImportBatch> fill) { var b = new ImportBatch(); fill(b); _s.ForAgent(agent).Commit(b); }

    void Chat(string agent, string id, string folder, params string[] texts) => Commit(agent, b =>
    {
        b.Conversations.Add(new() { SourceId = id, Title = "Chat " + id, Folder = folder, StartedAt = T, LastActiveAt = T.AddMinutes(texts.Length) });
        b.Paths.Add(new(id, folder, PathUse.WorkingFolder, T, T, 1));
        for (int i = 0; i < texts.Length; i++) b.Messages.Add(new(id, "m" + i, i, i % 2 == 0 ? MessageRole.User : MessageRole.Assistant, texts[i], T.AddMinutes(i)));
    });

    [Fact]
    public void Search_finds_words_across_agents_and_respects_the_agent_filter()
    {
        Chat(AgentIds.Claude, "a", "D:/src/app", "please add a frobnicator", "done, the Frobnicator works");
        Chat(AgentIds.Codex, "b", "D:/src/app", "remove the frobnicator again");
        Assert.Equal(3, _s.Search("frobnic", new(), 50).Count);
        Assert.Single(_s.Search("frobnicator", new(Agents: [AgentIds.Codex]), 50));
        Assert.Empty(_s.Search("frobnicator missing", new(), 50));
        Assert.Contains(SearchHit.HitStart + "frobnicator" + SearchHit.HitEnd, _s.Search("please frobnicator", new(), 50)[0].Snippet);
    }

    [Theory]
    [InlineData("a AND (b")] [InlineData("NEAR(")] [InlineData("\"open phrase")] [InlineData("col:x -y *")] [InlineData("***")] [InlineData("")]
    public void Search_accepts_any_text(string text) => _ = _s.Search(text, new(), 10);

    [Fact]
    public void Repeated_message_replaces_the_text_and_the_index()
    {
        Chat(AgentIds.Claude, "a", "D:/src/app", "first wording");
        Chat(AgentIds.Claude, "a", "D:/src/app", "second wording");
        Assert.Empty(_s.Search("first", new(), 10));
        Assert.Single(_s.Search("second", new(), 10));
        Assert.Equal(1, _s.GetConversations(new(), 0, 10).Single().UserMessages);
    }

    [Fact]
    public void Usage_keeps_the_highest_count_once_and_the_lowest_owner()
    {
        Commit(AgentIds.Claude, b => { b.Usage.Add(new("msg1", "copy-session", "m", T, 10, 5, 100, 7, 2)); b.Usage.Add(new("msg1", "own-session", "m", T, 10, 5, 100, 20, 1)); });
        Commit(AgentIds.Claude, b => b.Usage.Add(new("msg1", "copy-session", "m", T, 10, 5, 100, 12, 2)));
        Assert.Equal(new TokenSum(10, 5, 100, 20), _s.GetAgentTotals(T).Single().Tokens);
        Assert.Equal(20, _s.GetConversation(_s.FindConversation(AgentIds.Claude, "own-session")!.Value)!.Tokens.Output);
        Assert.Equal(0, _s.GetConversation(_s.FindConversation(AgentIds.Claude, "copy-session")!.Value)!.Tokens.Output);
    }

    [Fact]
    public void Token_sums_follow_every_correction_and_count_the_last_week_apart()
    {
        Commit(AgentIds.Claude, b =>
        {
            b.Usage.Add(new("old", "s", "m", T.AddDays(-20), 1, 2, 3, 4));
            b.Usage.Add(new("new", "s", "m", T.AddHours(-2), 10, 20, 30, 40));
            b.Usage.Add(new("undated", "s", "m", null, 5, 0, 0, 0));
        });
        // The same call again: with higher numbers, with a later time, and with a time for the first time
        Commit(AgentIds.Claude, b => { b.Usage.Add(new("new", "s", "m", T, 10, 20, 30, 45)); b.Usage.Add(new("undated", "s", "m", T.AddDays(-1), 5, 0, 0, 1)); });
        Commit(AgentIds.Codex, b => b.Usage.Add(new("new", "s", "m", T, 7, 0, 0, 7)));
        var t = _s.GetAgentTotals(T).ToDictionary(x => x.Agent);
        Assert.Equal(new TokenSum(16, 22, 33, 50), t[AgentIds.Claude].Tokens);
        Assert.Equal(new TokenSum(15, 20, 30, 46), t[AgentIds.Claude].TokensLast7Days);
        Assert.Equal(new TokenSum(7, 0, 0, 7), t[AgentIds.Codex].Tokens);
    }

    [Fact]
    public void Subagent_records_belong_to_the_first_conversation_also_when_the_parent_arrives_late()
    {
        Commit(AgentIds.Claude, b =>
        {
            b.Conversations.Add(new() { SourceId = "child-of-child", ParentSourceId = "child-session", Kind = ConversationKind.Subagent });
            b.Paths.Add(new("child-of-child", "D:/wt/x/file.cs", PathUse.Edit, T, T, 3));
        });
        Commit(AgentIds.Claude, b => b.Conversations.Add(new() { SourceId = "child-session", ParentSourceId = "root-session", Kind = ConversationKind.Subagent }));
        Chat(AgentIds.Claude, "root-session", "D:/src/app", "hello");
        long root = _s.FindConversation(AgentIds.Claude, "root-session")!.Value;
        var e = Assert.Single(_s.GetEdits("d:/wt/x", []));
        Assert.Equal((root, 3), (e.ConversationId, e.Count));
        Assert.Equal(2, _s.GetConversation(root)!.Subagents);
    }

    [Fact]
    public void Edits_in_nested_worktrees_and_in_folders_with_the_same_prefix_do_not_count()
    {
        Commit(AgentIds.Codex, b =>
        {
            foreach (var p in (string[])["D:\\src\\app\\a.cs", "/d/src/app/.claude/worktrees/w/b.cs", "D:/src/app2/c.cs"]) b.Paths.Add(new("c", p, PathUse.Edit, T, T, 1));
        });
        Assert.Equal(1, _s.GetEdits("d:/src/app", ["d:/src/app/.claude/worktrees/w"]).Single().Count);
    }

    [Fact]
    public void Conversations_map_to_the_repository_by_folder_worktree_command_and_remote_url()
    {
        Chat(AgentIds.Claude, "inmain", "D:/src/app/sub", "x");
        Chat(AgentIds.Claude, "ingone", "D:/work/task/app", "x");
        Commit(AgentIds.Codex, b => b.GitActions.Add(new("maker", "1", GitVerb.WorktreeAdd, "f", "D:/work/task/app", "D:/src/app", T, T, true, false, false, "git worktree add")));
        Commit(AgentIds.Codex, b => { b.Conversations.Add(new() { SourceId = "byurl", Folder = "D:/gone/app", RemoteUrl = "https://github.com/me/App.git" }); b.Messages.Add(new("byurl", "1", 1, MessageRole.User, "x", T)); });
        Chat(AgentIds.Claude, "other", "D:/src/other", "x");
        _s.MapConversations([new("r1", ["d:/src/app"], "git@github.com:me/app")]);
        Assert.Equal(["byurl", "ingone", "inmain"], _s.GetConversations(new("r1"), 0, 10).Select(c => c.SourceId).Order());
        Assert.Equal(2, _s.GetRepoConversationCounts()["r1"][AgentIds.Claude].Count);
    }

    [Fact]
    public void The_main_repository_of_a_chat_is_the_one_with_the_most_work()
    {
        Chat(AgentIds.Claude, "a", "D:/src/one", "x");
        Chat(AgentIds.Claude, "b", "D:/src/one", "x");
        Chat(AgentIds.Claude, "nowhere", "D:/other", "x");
        Commit(AgentIds.Claude, b => b.Paths.Add(new("b", "D:/src/two/f.cs", PathUse.Edit, T, T, 3)));
        _s.MapConversations([new("one", ["d:/src/one"], null), new("two", ["d:/src/two"], null)]);
        var ids = _s.GetConversations(new(), 0, 10).ToDictionary(c => c.SourceId, c => c.Id);
        var main = _s.GetMainRepos(ids.Values);
        Assert.Equal(("one", "two", 2), (main[ids["a"]], main[ids["b"]], main.Count));
        Assert.Empty(_s.GetMainRepos([]));
    }

    [Fact]
    public void Commit_claims_match_by_short_hash()
    {
        var oid = "0123456789abcdef0123456789abcdef01234567";
        Commit(AgentIds.Claude, b => { b.Commits.Add(new("c", "0123456", "x", null, T)); b.Commits.Add(new("c", "0123457", "x", null, T)); });
        Assert.Single(_s.GetCommitClaims([oid]));
    }

    [Fact]
    public void Message_position_agrees_with_the_list()
    {
        Chat(AgentIds.Claude, "a", "D:/x", "one", "two", "three", "four");
        var id = _s.GetConversations(new(), 0, 1)[0].Id;
        var all = _s.GetMessages(id, false, 0, 100);
        for (int i = 0; i < all.Count; i++) Assert.Equal(i, _s.GetMessagePosition(all[i].Id, false));
    }

    [Fact]
    public void Merge_cache_returns_the_newest_merged_verdict()
    {
        IMergeCache m = _s;
        m.Set("r", "tip", "base1", new(MergeState.MergedBySquash, "c1", null));
        m.Set("r", "tip", "base2", new(MergeState.NotMerged, null, true));
        Assert.Equal(MergeState.NotMerged, m.Get("r", "tip", "base2")!.State);
        Assert.Equal("c1", m.GetMergedBefore("r", "tip")!.MergedCommit);
        Assert.Null(m.Get("r", "tip", "base3"));
    }

    [Fact]
    public void A_failed_import_changes_nothing()
    {
        Assert.ThrowsAny<Exception>(() => Commit(AgentIds.Claude, b =>
        {
            b.Conversations.Add(new() { SourceId = "x", Title = "t" });
            b.Messages.Add(new("x", "1", 1, MessageRole.User, null!, T));
        }));
        Chat(AgentIds.Claude, "x", "D:/x", "works after the failure");
        Assert.Equal("Chat x", _s.GetConversations(new(), 0, 10).Single().Title);
    }

    /// <summary>For Claude, Codex, Cursor and Antigravity the same: the store hides, not the reader.</summary>
    [Fact]
    public void Secrets_do_not_get_into_the_file_and_the_rest_of_a_record_stays()
    {
        const string Key = "sk-proj-AAAAAAAAAAAAAAAAAAAA", Mail = "jane.doe@example.com", Password = "Hunter2secret";
        var filler = new string('x', 150);
        foreach (var agent in (string[])[AgentIds.Claude, AgentIds.Codex, AgentIds.Cursor, AgentIds.Antigravity])
            Commit(agent, b =>
            {
                b.Conversations.Add(new() { SourceId = "c", Title = $"Write to {Mail}", Folder = "D:/wt/@me", LastActiveAt = T });
                b.Messages.Add(new("c", "1", 1, MessageRole.User, $"Use the key {Key} and write to {Mail}, password={Password}. The widget is good.", T));
                b.Messages.Add(new("c", "2", 2, MessageRole.Tool, $"Shell: {filler} git push https://me:{Password}{filler}@example.com/x", T));
                b.Messages.Add(new("c", "3", 3, MessageRole.Notice, $"Failed: token={Password}", T));
                b.GitActions.Add(new("c", "1", GitVerb.WorktreeAdd, "fix/token=abcdef", "D:/wt/jane@example.com", "D:/src/app", T, T, true, false, false, $"git -c user.email={Mail} -C $repo worktree add D:/wt/jane@example.com -b fix/x"));
                b.GitActions.Add(new("c", "2", GitVerb.BranchCreate, "x", null, "D:/src/app", T, T, true, false, false, $"git branch x https://me:{Password}@example.com/r"));
            });
        foreach (var c in _s.GetConversations(new(), 0, 10))
        {
            Assert.Equal(("Write to ***", "D:\\wt\\@me"), (c.Title, c.Folder));
            Assert.Equal(["Use the key *** and write to ***, password=*** The widget is good.", $"Shell: {filler} git push https://***@example.com/x", "Failed: token=***"], _s.GetMessages(c.Id, true, 0, 10).Select(m => m.Text));
        }
        Assert.Equal(4, _s.Search("widget good", new(), 10).Count);
        // The attribution reads names and folders from these
        var add = _s.GetRefActions().First(a => a.Verb == GitVerb.WorktreeAdd);
        Assert.Equal(("fix/token=abcdef", "d:/wt/jane@example.com", "git -c user.email=*** -C $repo worktree add D:/wt/*** -b fix/x"), (add.Branch, add.PathKey, add.Command));
        Assert.Equal("git branch x https://example.com/r", Attributor.ShortCommand(_s.GetRefActions().First(a => a.Verb == GitVerb.BranchCreate).Command));
        _s.Dispose();
        var bytes = System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(_s.FilePath)).Replace("d:/wt/jane@example.com", "");
        Assert.All((string[])[Key, Mail, Password, "jane.doe", "hunter2secret"], x => Assert.DoesNotContain(x, bytes));
    }

    /// <summary>The commit itself does not do it, because that would keep the write lock while the drive is busy.</summary>
    [Fact]
    public void The_log_is_moved_into_the_file_between_imports_and_small_writes_go_on()
    {
        var random = new Random(1);
        string Words(int n) => string.Join(' ', Enumerable.Range(0, n).Select(_ => random.Next(500).ToString()));
        var batches = Enumerable.Range(0, 20).Select(i =>
        {
            var b = new ImportBatch();
            b.Conversations.Add(new() { SourceId = $"chat-{i:00}" });
            for (int m = 0; m < 250; m++) b.Messages.Add(new($"chat-{i:00}", "m" + m, m, MessageRole.User, "needle " + Words(1500), T));
            return b;
        }).ToList();
        long log = 0;
        bool done = false;
        int marks = 0;
        var user = new Thread(() => { while (!Volatile.Read(ref done)) { _s.SetTodoMark("r", "k" + marks++, new("f", TodoState.Done, null)); Thread.Sleep(5); } });
        user.Start();
        Parallel.ForEach(batches, new ParallelOptions { MaxDegreeOfParallelism = 3 }, b =>
        {
            _s.ForAgent(AgentIds.Claude).Commit(b);
            lock (batches) log = Math.Max(log, new FileInfo(_s.FilePath + "-wal").Length);
        });
        Volatile.Write(ref done, true);
        user.Join();
        Assert.Equal((20, marks), (_s.CountConversations(new()), _s.GetTodoMarks().Count));
        Assert.Equal(250, _s.CountMessages(_s.FindConversation(AgentIds.Claude, "chat-07")!.Value, true));
        Assert.Equal(200, _s.Search("needle", new(), 200).Count);
        Assert.InRange(log, 16_000_000, 64_000_000);
        Assert.True(new FileInfo(_s.FilePath).Length > log, "Nothing was moved.");
    }

    [Fact]
    public void A_long_tool_line_is_cut_after_a_whole_character()
    {
        Commit(AgentIds.Claude, b => b.Messages.Add(new("c", "1", 1, MessageRole.Tool, new string('x', 198) + "\U0001F600" + new string('y', 50), T)));
        Assert.Equal(new string('x', 198) + "…", _s.GetMessages(1, true, 0, 1)[0].Text);
    }

    [Fact]
    public void Settings_survive_a_damaged_file()
    {
        var f = _dir.Write("settings.json", "{ not json");
        var s = new SettingsStore(f);
        s.Update(x => x with { Theme = "dark", Repos = x.Repos.Add(new() { Id = "1", Path = "D:\\x", LocalBranches = ["main", "dev"] }) });
        var again = new SettingsStore(f).Current;
        Assert.Equal("dark", again.Theme);
        Assert.Equal(["main", "dev"], again.Repos.Single().LocalBranches);
        Assert.Single(Directory.GetFiles(_dir.Path, "settings.json.damaged-*"));
    }
}
