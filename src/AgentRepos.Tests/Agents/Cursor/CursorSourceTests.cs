using AgentRepos.Core;
using AgentRepos.Core.Agents.Cursor;
using AgentRepos.Core.Model;
using AgentRepos.Core.Storage;
using static AgentRepos.Tests.Agents.Cursor.CursorRows;

namespace AgentRepos.Tests.Agents.Cursor;

/// <summary>Chats in Cursor's database.</summary>
public sealed class CursorSourceTests : IDisposable
{
    static readonly DateTimeOffset T = CursorFixture.T;
    readonly CursorFixture _f = new();
    public void Dispose() => _f.Dispose();

    static object Window(string folder) => new { id = "w", uri = new { fsPath = folder, path = "/" + folder.Replace((char)92, '/') } };

    void Simple(string id, params string[] texts) => _f.Write(w =>
    {
        w.Header(id, new { name = "Chat " + id, workspaceIdentifier = Window("D:/src/app") }, T, T.AddMinutes(texts.Length));
        w.Part(id, 0, [.. texts.Select((_, i) => (object)$"b{i}")]);
        for (int i = 0; i < texts.Length; i++) w.Bubble(id, "b" + i, i % 2 == 0 ? User(texts[i], T.AddMinutes(i)) : Says(texts[i], T.AddMinutes(i)));
    });

    [Fact]
    public async Task First_sync_reads_the_chat_with_its_facts()
    {
        const string id = "chat-first";
        _f.Write(w =>
        {
            w.Header(id, new
            {
                name = "Add a widget", createdOnBranch = "main", workspaceIdentifier = Window("d:\\src\\app"),
                trackedGitRepos = new[] { new { repoPath = "d:/src/app", branches = new[] { new { branchName = "feature/widget", lastInteractionAt = T.AddMinutes(5).ToUnixTimeMilliseconds() } } } }
            }, T, T.AddMinutes(9), archived: true);
            w.Order(id, "u1", "a1", "t1", "t2", "t3", "a2");
            w.Bubble(id, "u1", User("please add a widget", T, "model-x"));
            w.Bubble(id, "a1", Says("I will add it", T.AddMinutes(1)));
            w.Bubble(id, "t1", Edit("d:\\src\\app\\widget.cs", T.AddMinutes(2)));
            w.Bubble(id, "t2", Shell("git checkout -b feature/widget && git commit -m x", "d:\\src\\app", "Switched to a new branch 'feature/widget'\n[feature/widget 1234abc] x\n", T.AddMinutes(3), T.AddMinutes(3).AddSeconds(20)));
            w.Bubble(id, "t3", Shell("gh pr create --fill", "d:\\src\\app", "https://github.com/owner/app/pull/17\n", T.AddMinutes(4)));
            w.Bubble(id, "a2", Says("Done", T.AddMinutes(5)));
        });
        await _f.Sync();

        var c = Assert.Single(_f.Chats);
        Assert.Equal(("Add a widget", "D:\\src\\app", "main", "model-x", true), (c.Title, c.Folder, c.Branch, c.Model, c.Archived));
        Assert.Equal((T, T.AddMinutes(9), 1, 2), (c.StartedAt!.Value, c.LastActiveAt!.Value, c.UserMessages, c.AssistantMessages));
        Assert.Equal((TokenCoverage.NotRecorded, true), (c.Coverage, c.Note!.Contains("January 2026")));
        Assert.Equal(["please add a widget", "I will add it", "Edit: d:\\src\\app\\widget.cs", "Shell: git checkout -b feature/widget && git commit -m x", "Shell: gh pr create --fill", "Done"], _f.Texts(id));

        var a = Assert.Single(_f.Index.GetRefActions());
        Assert.Equal((GitVerb.BranchCreate, "feature/widget", "d:/src/app", true, true), (a.Verb, a.Branch, a.FolderKey, a.Succeeded, a.Confirmed));
        Assert.Equal((T.AddMinutes(3), T.AddMinutes(3).AddSeconds(20)), (a.StartedAt!.Value, a.EndedAt!.Value));
        Assert.Single(_f.Index.GetCommitActions(T, T.AddHours(1)));
        Assert.Equal("feature/widget", Assert.Single(_f.Index.GetCommitClaims(["1234abc000000000000000000000000000000000"])).Branch);
        var link = Assert.Single(_f.Index.GetBranchLinks());
        Assert.Equal(("feature/widget", "d:/src/app", BranchRelation.Interacted, T.AddMinutes(5)), (link.Branch, link.RepoPathKey, link.Relation, link.At!.Value));
        Assert.Equal((17, "owner/app"), Assert.Single(_f.Index.GetPullRequests()) is var p ? (p.Number, p.Repository) : default);
        Assert.Equal(1, Assert.Single(_f.Index.GetEdits("d:/src/app", [])).Count);
        Assert.Single(_f.Index.GetSessions("d:/src/app", []));
        Assert.Single(_f.Index.Search("widget please", new(), 10));
    }

    [Fact]
    public async Task Second_sync_without_changes_writes_nothing()
    {
        Simple("chat-one", "question", "answer");
        _f.Transcript("d-src-app", "cli-chat", CursorFixture.Ask("from the command line"));
        _f.CommandLineChat("D:\\src\\app", "cli-chat", """{"cwd":"D:\\src\\app","createdAtMs":1781524800000,"updatedAtMs":1781524900000}""");
        await _f.Sync();
        long version = _f.Index.Version;
        await _f.Sync();
        await _f.SyncChanged(_f.Storage);
        await _f.NewSource().SyncAsync(_f.Index.ForAgent(AgentIds.Cursor), SyncRequest.Everything, null, TestContext.Current.CancellationToken);
        Assert.Equal(version, _f.Index.Version);
        Assert.Equal(2, _f.Chats.Count);
    }

    [Fact]
    public async Task Append_reads_only_the_new_messages_and_counts_edits_once()
    {
        const string id = "chat-grow";
        _f.Write(w =>
        {
            w.Header(id, new { workspaceIdentifier = Window("D:/src/app") }, T, T.AddMinutes(1));
            w.Part(id, 0, "u1", "t1");
            w.Bubble(id, "u1", User("first question", T));
            w.Bubble(id, "t1", Edit("D:/src/app/a.cs", T.AddMinutes(1)));
        });
        await _f.Sync();
        _f.Write(w =>
        {
            w.Header(id, new { name = "Named later", workspaceIdentifier = Window("D:/src/app") }, T, T.AddMinutes(5));
            w.Part(id, 0, "u1", "t1", "t2");
            w.Part(id, 1, "a1");
            w.Bubble(id, "u1", User("changed text of an old message is not read again", T));
            w.Bubble(id, "t2", Edit("D:/src/app/a.cs", T.AddMinutes(4)));
            w.Bubble(id, "a1", Says("second answer", T.AddMinutes(5)));
        });
        await _f.SyncChanged(_f.Storage);
        Assert.Equal(["first question", "Edit: D:/src/app/a.cs", "Edit: D:/src/app/a.cs", "second answer"], _f.Texts(id));
        var e = Assert.Single(_f.Index.GetEdits("d:/src/app", []));
        Assert.Equal((2, T.AddMinutes(1), T.AddMinutes(4)), (e.Count, e.First!.Value, e.Last!.Value));
        Assert.Equal(("Named later", T.AddMinutes(5)), (_f.Chat(id).Title, _f.Chat(id).LastActiveAt!.Value));
        Assert.Equal(1, Assert.Single(_f.Index.GetSessions("d:/src/app", [])).Count);
    }

    [Fact]
    public async Task Rewritten_message_list_is_read_again_from_the_start()
    {
        const string id = "chat-undo";
        _f.Write(w =>
        {
            w.Header(id, new { name = "x" }, T, T.AddMinutes(1));
            w.Part(id, 0, "u1", "t1", "a1");
            w.Bubble(id, "u1", User("first question", T));
            w.Bubble(id, "t1", Edit("D:/src/app/a.cs", T));
            w.Bubble(id, "a1", Says("forgotten answer", T));
        });
        await _f.Sync();
        _f.Write(w =>
        {
            w.Header(id, new { name = "x" }, T, T.AddMinutes(2));
            w.Part(id, 0, "u1", "u2", "a2");
            w.Bubble(id, "u2", User("better question", T.AddMinutes(1)));
            w.Bubble(id, "a2", Says("better answer", T.AddMinutes(2)));
        });
        await _f.SyncChanged(_f.Storage);
        Assert.Equal(["first question", "better question", "better answer"], _f.Texts(id));
        Assert.Empty(_f.Index.GetEdits("d:/src/app", []));
        Assert.Empty(_f.Index.Search("forgotten", new(), 10));
    }

    [Fact]
    public async Task Message_that_is_still_written_is_read_again_and_its_edit_counts_once()
    {
        const string id = "chat-live";
        _f.Now = T.AddMinutes(1);
        _f.Write(w =>
        {
            w.Header(id, new { name = "x" }, T);
            w.Part(id, 0, "u1", "t1", "a1");
            w.Bubble(id, "u1", User("go", T));
            w.Bubble(id, "t1", Edit("D:/src/app/a.cs", T, "loading"));
            w.Bubble(id, "a1", Says("The ans", T));
        });
        await _f.Sync();
        Assert.Empty(_f.Index.GetEdits("d:/src/app", []));
        _f.Write(w =>
        {
            // The list of chats and the order did not change.
            w.Bubble(id, "t1", Edit("D:/src/app/a.cs", T));
            w.Bubble(id, "a1", Says("The answer is complete", T));
        });
        for (int i = 0; i < 3; i++) await _f.SyncChanged(_f.Storage);
        Assert.Equal(["go", "Edit: D:/src/app/a.cs", "The answer is complete"], _f.Texts(id));
        Assert.Equal(1, Assert.Single(_f.Index.GetEdits("d:/src/app", [])).Count);
    }

    [Fact]
    public async Task Other_writes_of_a_running_Cursor_change_nothing_in_the_index()
    {
        _f.Now = T.AddMinutes(10);
        _f.Write(w =>
        {
            w.Header("chat-empty", new { name = "New chat", workspaceIdentifier = Window("D:/src/app"), trackedGitRepos = new[] { new { repoPath = "D:/src/app" } } }, T, T.AddMinutes(9));
            w.Detail("chat-empty", new { originalFileStates = new Dictionary<string, object> { ["file:///d%3A/src/app/a.cs"] = new { } } });
            w.Header("chat-recent", new { name = "x", workspaceIdentifier = Window("D:/src/app") }, T, T.AddMinutes(8));
            w.Part("chat-recent", 0, "u1", "t1", "a1");
            w.Bubble("chat-recent", "u1", User("question", T));
            w.Bubble("chat-recent", "t1", Edit("D:/src/app/a.cs", T, "loading"));
            w.Bubble("chat-recent", "a1", Says("answer", T.AddMinutes(8)));
            w.Header("chat-file", new { name = "x", workspaceIdentifier = Window("D:/src/app") }, T, T.AddMinutes(7));
        });
        _f.Transcript("d-src-app", "chat-file", CursorFixture.Ask("only here") + CursorFixture.Line("assistant", CursorFixture.Use("Write", new { path = "D:/src/app/b.cs" })));
        await _f.Sync();
        long version = _f.Index.Version;
        for (int i = 0; i < 3; i++)
        {
            _f.Write(w => w.Item("some.setting", i));
            await _f.SyncChanged(_f.Storage);
            await _f.Sync();
        }
        Assert.Equal(version, _f.Index.Version);
        // One count per chat. The empty chat has none, and the edit that still runs is not counted.
        Assert.Equal([("chat-file", 1), ("chat-recent", 1)], _f.Index.GetSessions("d:/src/app", []).Select(s => (_f.Index.GetConversation(s.ConversationId)!.SourceId, s.Count)).Order());
        Assert.Equal(1, Assert.Single(_f.Index.GetEdits("d:/src/app", [])).Count);

        // A new title of the empty chat is news, but its folder is still not counted.
        for (int i = 0; i < 2; i++)
        {
            _f.Write(w => w.Header("chat-empty", new { name = "Title " + i, workspaceIdentifier = Window("D:/src/app") }, T, T.AddMinutes(9)));
            await _f.SyncChanged(_f.Storage);
        }
        Assert.Equal(2, _f.Index.GetSessions("d:/src/app", []).Count);
        _f.Write(w => { w.Part("chat-empty", 0, "u1"); w.Bubble("chat-empty", "u1", User("first words", T)); });
        await _f.SyncChanged(_f.Storage);
        Assert.Equal(1, _f.Index.GetSessions("d:/src/app", []).Single(s => _f.Index.GetConversation(s.ConversationId)!.SourceId == "chat-empty").Count);
    }

    [Fact]
    public async Task Listed_message_that_is_written_later_is_not_lost()
    {
        const string id = "chat-late";
        _f.Now = T.AddMinutes(10);
        _f.Write(w =>
        {
            w.Header(id, new { name = "x" }, T, T.AddMinutes(9));
            w.Part(id, 0, "u1", "late", "a1");
            w.Bubble(id, "u1", User("question", T));
            w.Bubble(id, "a1", Says("answer", T.AddMinutes(2)));
        });
        await _f.Sync();
        Assert.Equal(["question", "answer"], _f.Texts(id));
        _f.Write(w => w.Bubble(id, "late", Edit("D:/src/app/a.cs", T.AddMinutes(1))));
        await _f.SyncChanged(_f.Storage);
        await _f.SyncChanged(_f.Storage);
        Assert.Equal(["question", "Edit: D:/src/app/a.cs", "answer"], _f.Texts(id));
        Assert.Equal(1, Assert.Single(_f.Index.GetEdits("d:/src/app", [])).Count);
    }

    [Fact]
    public async Task Order_comes_from_the_numbered_parts_first_and_not_from_keys_or_times()
    {
        const string id = "chat-order";
        _f.Write(w =>
        {
            w.Header(id, new { name = "x" });
            w.Order(id, "9", "10");
            w.Part(id, 1, "10", "2");
            w.Part(id, 0, "9", "1");
            w.Bubble(id, "9", User("one", T.AddSeconds(5)));
            w.Bubble(id, "1", Says("two", T));
            w.Bubble(id, "10", Says("three", T.AddSeconds(1)));
            w.Bubble(id, "2", Says("four"));
        });
        await _f.Sync();
        Assert.Equal(["one", "two", "three", "four"], _f.Texts(id));
    }

    [Fact]
    public async Task Message_ids_can_have_separators_and_line_ends()
    {
        const string id = "chat-ids", odd = "0f/t:call-7\nfc_9_1", odd2 = "0f/s:11";
        _f.Write(w =>
        {
            w.Header(id, new { name = "x" });
            w.Part(id, 0, odd2, odd);
            w.Bubble(id, odd, Says("second"));
            w.Bubble(id, odd2, User("first"));
            // Inline format: the key range of a chat must not take the messages of the next one.
            w.Header("next-" + id, new { name = "y" });
            w.Order("next-" + id, odd2);
            w.Bubble("next-" + id, odd2, User("listed"));
            w.Bubble("next-" + id, odd, Says("not listed"));
        });
        await _f.Sync();
        Assert.Equal(["first", "second"], _f.Texts(id));
        Assert.Equal(["listed", "not listed"], _f.Texts("next-" + id));
    }

    [Fact]
    public async Task Messages_outside_the_list_are_shown_by_time_in_the_old_format_only()
    {
        const string old = "chat-old-format", young = "chat-new-format";
        _f.Write(w =>
        {
            foreach (var id in (string[])[old, young])
            {
                w.Header(id, new { name = "x" });
                if (id == old) w.Order(id, "u1", "a1", "t1"); else w.Part(id, 0, "u1", "a1", "t1");
                w.Bubble(id, "u1", User("question", T));
                w.Bubble(id, "a1", Says("answer", T.AddMinutes(10)));
                w.Bubble(id, "t1", Shell("git switch -c listed", null, "", T.AddMinutes(11), call: "call-1"));
                w.Bubble(id, "0-undone", Says("undone answer", T.AddMinutes(5)));
                w.Bubble(id, "1-copy", Says(" answer ", T.AddMinutes(20)));
                w.Bubble(id, "2-copy", Shell("git switch -c listed", null, "", T.AddMinutes(20), call: "call-1"));
                w.Bubble(id, "3-only-here", Shell("git switch -c unlisted", null, "", T.AddMinutes(30), call: "call-2"));
            }
        });
        await _f.Sync();
        Assert.Equal(["question", "undone answer", "answer", "Shell: git switch -c listed", "Shell: git switch -c unlisted"], _f.Texts(old));
        Assert.Contains("2 messages are not in Cursor's own list", _f.Chat(old).Note);
        Assert.Equal(["question", "answer", "Shell: git switch -c listed"], _f.Texts(young));
        Assert.DoesNotContain("own list", _f.Chat(young).Note);
        long version = _f.Index.Version;
        await _f.Sync();
        Assert.Equal(version, _f.Index.Version);
    }

    [Fact]
    public async Task Chat_with_messages_but_without_a_list_is_read_once_and_not_from_its_transcript()
    {
        const string id = "chat-no-list";
        _f.Write(w => { w.Header(id, new { name = "x" }); w.Bubble(id, "u1", User("not in a list", T)); w.Bubble(id, "t1", Edit("D:/src/app/a.cs", T.AddMinutes(1))); });
        var path = _f.Transcript("d-src-app", id, CursorFixture.Ask("the same question"));
        await _f.Sync();
        long version = _f.Index.Version;
        await _f.Sync();
        await _f.SyncChanged(Path.GetDirectoryName(path)!);
        Assert.Equal(version, _f.Index.Version);
        Assert.Equal(["not in a list", "Edit: D:/src/app/a.cs"], _f.Texts(id));
        Assert.Equal(1, Assert.Single(_f.Index.GetEdits("d:/src/app", [])).Count);
        // The list arrives later.
        _f.Write(w => { w.Part(id, 0, "u1", "t1", "a1"); w.Bubble(id, "a1", Says("answer", T)); });
        await _f.SyncChanged(_f.Storage, Path.GetDirectoryName(path)!);
        Assert.Equal(["not in a list", "Edit: D:/src/app/a.cs", "answer"], _f.Texts(id));
        Assert.Equal(1, Assert.Single(_f.Index.GetEdits("d:/src/app", [])).Count);
    }

    [Fact]
    public async Task Injected_messages_thinking_and_empty_texts_are_left_out()
    {
        const string id = "chat-injected";
        _f.Write(w =>
        {
            w.Header(id, new { name = "x" });
            w.Part(id, 0, "u1", new { bubbleId = "think", type = 2, grouping = new { capabilityType = 30 } }, "think2", new { bubbleId = "sim", type = 1, grouping = new { isSimulatedMsg = true } }, "sim2", "empty", "other", "a1", "a1");
            w.Bubble(id, "u1", User("question"));
            w.Bubble(id, "think", new { type = 2, capabilityType = 30, text = "hidden thought" });
            w.Bubble(id, "think2", new { type = 2, capabilityType = 30, text = "hidden thought" });
            w.Bubble(id, "sim", new { type = 1, text = "a task ended" });
            w.Bubble(id, "sim2", new { type = 1, text = "a task ended", isSimulatedMsg = true, simulatedMsgReason = 3 });
            w.Bubble(id, "empty", Says("  "));
            w.Bubble(id, "other", new { type = 2, capabilityType = 22, text = "marker" });
            w.Bubble(id, "a1", Says("answer"));
        });
        await _f.Sync();
        Assert.Equal(["question", "answer"], _f.Texts(id));
    }

    [Fact]
    public async Task Damaged_records_are_skipped()
    {
        const string id = "chat-damaged";
        _f.Write(w =>
        {
            w.Header("chat-bad-header", "{ broken");
            w.Header("chat-null-detail", new { name = "x" });
            w.Kv("composerData:chat-null-detail", null);
            w.Header("chat-array-detail", "[1,2]");
            w.Detail("chat-array-detail", "[]");
            w.Header(id, new { name = 5, trackedGitRepos = new object[] { 1, new { repoPath = 2 }, new { repoPath = "D:/src/app", branches = "none" } }, workspaceIdentifier = new { uri = "text" }, subagentInfo = (string?)null });
            w.Part(id, 0, "missing", "null", "cut", "wrong", "args", "half", "a1");
            w.Kv($"composerConvHeaders:{id}:000001", "[{\"bubbleId\":\"a2\"},{\"bubb");
            w.Bubble(id, "null", null);
            w.Bubble(id, "cut", "{\"type\":1,\"text\":\"cut");
            w.Bubble(id, "wrong", "{\"type\":\"1\",\"text\":{},\"createdAt\":\"yesterday\"}");
            w.Bubble(id, "args", "{\"type\":2,\"capabilityType\":15,\"createdAt\":1e300,\"toolFormerData\":{\"name\":\"run_terminal_command_v2\",\"params\":\"{\\\"command\\\":\\\"git st\",\"result\":\"oops\",\"status\":\"completed\"}}");
            // JavaScript cuts a text in an emoji: half of a pair stays.
            w.Bubble(id, "half", "{\"type\":1,\"text\":\"smile " + (char)92 + "ud83d\\n" + (char)92 + "ud83d" + (char)92 + "ude00\"}");
            w.Bubble(id, "a1", Says("fine"));
            w.Bubble(id, "a2", Says("also fine"));
        });
        await _f.Sync();
        var texts = _f.Texts(id);
        Assert.Equal("Shell", texts[0]);
        Assert.Equal("smile " + (char)0xFFFD + "\n" + char.ConvertFromUtf32(0x1F600), texts[1]);
        Assert.Equal(["fine", "also fine"], texts[2..]);
        Assert.Single(_f.Chats);
    }

    [Fact]
    public async Task Subagent_belongs_to_its_parent()
    {
        _f.Write(w =>
        {
            w.Header("parent-chat", new { name = "main" }, T);
            w.Part("parent-chat", 0, "u1");
            w.Bubble("parent-chat", "u1", User("start"));
            w.Header("helper-chat", new { name = "helper", subagentInfo = new { parentComposerId = "parent-chat", subagentTypeName = "explore" } }, T.AddMinutes(1), subagent: true);
            w.Part("helper-chat", 0, "u1", "t1");
            w.Bubble("helper-chat", "u1", User("task of the helper"));
            w.Bubble("helper-chat", "t1", Edit("D:/src/app/a.cs", T.AddMinutes(2)));
        });
        await _f.Sync();
        var c = Assert.Single(_f.Chats);
        Assert.Equal(("parent-chat", 1), (c.SourceId, c.Subagents));
        Assert.Equal("helper-chat", Assert.Single(_f.Index.GetSubagents(c.Id)).SourceId);
        Assert.Equal(c.Id, Assert.Single(_f.Index.GetEdits("d:/src/app", [])).ConversationId);
    }

    [Fact]
    public async Task Drafts_without_messages_stay_hidden()
    {
        _f.Write(w => { w.Header("draft-chat", new { isDraft = true, name = "draft" }); w.Detail("draft-chat", new { status = "none" }); });
        await _f.Sync();
        Assert.Empty(_f.Chats);
        Assert.Equal(0, _f.Index.GetAgentTotals(T).Single().TokensNotRecorded);
    }

    [Fact]
    public async Task Tokens_are_partial_or_not_recorded_but_never_zero_as_a_fact()
    {
        var old = new DateTimeOffset(2025, 11, 3, 9, 0, 0, TimeSpan.Zero);
        _f.Write(w =>
        {
            w.Header("with-tokens", new { name = "x" }, old);
            w.Order("with-tokens", "u1", "a1", "a2");
            w.Bubble("with-tokens", "u1", User("question", old, "model-x"));
            w.Bubble("with-tokens", "a1", Says("one", old, 1000, 50));
            w.Bubble("with-tokens", "a2", Says("two", old, 2000, 70));
            w.Header("without-tokens", new { name = "x" }, T);
            w.Part("without-tokens", 0, "u1");
            w.Bubble("without-tokens", "u1", User("question", T));
        });
        await _f.Sync();
        var c = _f.Chat("with-tokens");
        Assert.Equal((TokenCoverage.Partial, new TokenSum(3000, 0, 0, 120)), (c.Coverage, c.Tokens));
        Assert.StartsWith("Token counts are partial", c.Note);
        Assert.Equal((TokenCoverage.NotRecorded, TokenSum.Zero), (_f.Chat("without-tokens").Coverage, _f.Chat("without-tokens").Tokens));
        Assert.Contains("does not record token counts since January 2026", _f.Chat("without-tokens").Note);
        Assert.Empty(_f.Index.GetAgentTotals(T).Single().Quota);
    }

    [Fact]
    public async Task Missing_exit_code_means_success_only_for_a_finished_command_in_the_foreground()
    {
        const string id = "chat-exit";
        object Run(string branch, object? result, string status = "completed") => Tool("run_terminal_command_v2", new { command = "git branch " + branch, cwd = "D:/src/app" }, result, T, status);
        _f.Write(w =>
        {
            w.Header(id, new { name = "x" });
            w.Part(id, 0, "1", "2", "3", "4", "5", "6");
            w.Bubble(id, "1", Run("ok", new { output = "", rejected = false }));
            w.Bubble(id, "2", Run("failed", new { output = "fatal", rejected = false, exitCode = 128 }));
            w.Bubble(id, "3", Run("background", new { output = "", rejected = false, backgroundShellId = 4 }));
            w.Bubble(id, "4", Run("rejected", new { rejected = true }));
            w.Bubble(id, "5", Run("cancelled", null, "cancelled"));
            w.Bubble(id, "6", Tool("run_terminal_cmd", new { command = "git branch old-format" }, new { output = "", exitCodeV2 = 0, rejected = false }, T));
        });
        await _f.Sync();
        Assert.Equal(new Dictionary<string, bool?> { ["ok"] = true, ["failed"] = false, ["background"] = null, ["rejected"] = false, ["cancelled"] = false, ["old-format"] = true },
            _f.Index.GetRefActions().ToDictionary(a => a.Branch!, a => a.Succeeded));
        Assert.Null(_f.Index.GetRefActions().Single(a => a.Branch == "old-format").FolderKey);
    }

    [Fact]
    public async Task Old_shell_call_ends_before_the_next_message_that_is_not_a_tool()
    {
        const string id = "chat-end";
        _f.Write(w =>
        {
            w.Header(id, new { name = "x" });
            object Ref(string b, int cap, int second) => new { bubbleId = b, type = 2, createdAt = Iso(T.AddSeconds(second)), grouping = new { capabilityType = cap } };
            w.Part(id, 0, Ref("t1", 15, 0), Ref("t2", 15, 1), Ref("think", 30, 40), Ref("t3", 15, 50), Ref("late", 0, 5000));
            w.Bubble(id, "t1", Shell("git branch one", null, "", T));
            w.Bubble(id, "t2", Shell("git branch two", null, "", T.AddSeconds(1)));
            w.Bubble(id, "t3", Shell("git branch three", null, "", T.AddSeconds(50)));
            w.Bubble(id, "late", Says("after a pause", T.AddSeconds(5000)));
        });
        await _f.Sync();
        Assert.Equal([T.AddSeconds(40), T.AddSeconds(40), null], _f.Index.GetRefActions().Select(a => a.EndedAt));
    }

    [Fact]
    public async Task Edits_need_a_full_path_and_a_good_end()
    {
        const string id = "chat-edits";
        _f.Write(w =>
        {
            w.Header(id, new { name = "x", workspaceIdentifier = new { id = "w", configPath = new { path = "/d:/gone/all.code-workspace" } } });
            w.Detail(id, new
            {
                fullConversationHeadersOnly = new[] { "1", "2", "3", "4", "5", "6" }.Select(b => new { bubbleId = b }),
                originalFileStates = new Dictionary<string, object> { ["file:///d%3A/src/app/sub/rel.cs"] = new { }, ["file:///d%3A/src/app/only-here.cs"] = new { }, ["file:///d%3A/src/app/full.cs"] = new { } }
            });
            w.Bubble(id, "1", Edit("d:/src/app/full.cs", T));
            w.Bubble(id, "2", Edit("sub\\rel.cs", T));
            w.Bubble(id, "3", Edit("sub/unknown.cs", T));
            w.Bubble(id, "4", Edit("d:/src/app/failed.cs", T, "error"));
            w.Bubble(id, "5", Tool("apply_patch", new { relativeWorkspacePath = "d:/src/app/p1.cs" }, new { }, T, raw: new { patch = "*** Begin Patch\n*** Update File: d:/src/app/p1.cs\n@@\n*** Add File: d:/src/app/p2.cs\n*** End Patch" }));
            w.Bubble(id, "6", Tool("delete_file", new { relativeWorkspacePath = "d:/src/app/gone.cs" }, new { rejected = true }, T, "cancelled"));
        });
        await _f.Sync();
        var e = Assert.Single(_f.Index.GetEdits("d:/src/app", []));
        Assert.Equal((5, 5), (e.Count, e.Paths)); // full, sub/rel, p1, p2 and the one that only the list of changed files has
        Assert.Contains("Edit: sub/unknown.cs", _f.Texts(id));
    }

    [Fact]
    public async Task Folder_of_a_window_with_several_folders_is_the_repository_with_the_most_work()
    {
        var a = _f.Dir["work/repo-a"]; var b = _f.Dir["work/repo-b"]; var tree = _f.Dir["work/repo-a/.trees/x"];
        Directory.CreateDirectory(Path.Combine(a, ".git")); Directory.CreateDirectory(Path.Combine(b, ".git"));
        _f.Dir.Write("work/repo-a/.trees/x/.git", "gitdir: elsewhere");
        var file = _f.Dir.Write("work/all.code-workspace", """{ "folders": [ { "path": "repo-a" }, { "path": "repo-b" }, { "path": "D:/no-longer-a-repository" }, ], /* comment */ }""");
        object window = new { id = "w", configPath = new { fsPath = file } };
        _f.Write(w =>
        {
            w.Header("chat-edit-wins", new { name = "x", workspaceIdentifier = window });
            w.Part("chat-edit-wins", 0, "1", "2", "3", "4");
            w.Bubble("chat-edit-wins", "1", Tool("read_file_v2", new { targetFile = b + "/one.cs", effectiveUri = "" }, new { contents = "x" }));
            w.Bubble("chat-edit-wins", "2", Tool("ripgrep_raw_search", new { pattern = "x", path = b }));
            w.Bubble("chat-edit-wins", "3", Edit(tree + "/src/deep/new.cs"));
            w.Bubble("chat-edit-wins", "4", Says("done"));
            w.Header("chat-old-folder", new { name = "x", workspaceIdentifier = window });
            w.Part("chat-old-folder", 0, "1", "2");
            w.Bubble("chat-old-folder", "1", User("hello"));
            w.Bubble("chat-old-folder", "2", Edit("D:/no-longer-a-repository/src/a.cs"));
            w.Header("chat-no-paths", new { name = "x", workspaceIdentifier = window });
            w.Part("chat-no-paths", 0, "1");
            w.Bubble("chat-no-paths", "1", User("hello"));
        });
        await _f.Sync();
        Assert.Equal(PathNorm.Native(tree), _f.Chat("chat-edit-wins").Folder);
        Assert.Equal("D:\\no-longer-a-repository", _f.Chat("chat-old-folder").Folder);
        Assert.Null(_f.Chat("chat-no-paths").Folder);
        Assert.Empty(_f.Index.GetSessions(PathNorm.Key(b), []));
    }

    [Fact]
    public async Task Branch_without_a_repository_is_not_linked()
    {
        object At(string branch) => new { branchName = branch, lastInteractionAt = T.ToUnixTimeMilliseconds() };
        _f.Write(w =>
        {
            w.Header("chat-no-repo", new { name = "x", committedToBranch = "main", activeBranch = At("main") });
            w.Header("chat-one-repo", new { name = "x", committedToBranch = "topic", branches = new[] { At("topic"), At("other") }, trackedGitRepos = new[] { new { repoPath = "D:/src/app", branches = new[] { At("topic") } } } });
            w.Header("chat-empty-list", new { name = "x", trackedGitRepos = new[] { new { repoPath = "D:/src/app", branches = Array.Empty<object>() } } });
        });
        await _f.Sync();
        Assert.Equal([("other", BranchRelation.Interacted), ("topic", BranchRelation.Interacted), ("topic", BranchRelation.Wrote)],
            _f.Index.GetBranchLinks().Select(l => (l.Branch, l.Relation)).Order());
    }

    [Fact]
    public async Task Lists_of_worktrees_and_pull_requests_are_read()
    {
        long At(int minute) => T.AddMinutes(minute).ToUnixTimeMilliseconds();
        for (int i = 0; i < 27; i++) Directory.CreateDirectory(_f.Dir[$"home/.cursor/worktrees/app/t{i}"]);
        _f.Write(w =>
        {
            w.Item(CursorRegistry.WorktreeKey, Enumerable.Range(0, 28).Select(i => (object)new
            { path = _f.Dir[$"home/.cursor/worktrees/app/t{i}"], createdAt = At(i), lastAccessedAt = At(100 + i), sourceRepoRootPath = "/d:/src/app", ownership = "cursor-managed", commitHash = "1234567" }).Append(5).ToArray());
            w.Item(CursorRegistry.PullRequestPrefix + "github.com/owner/App::topic", new { prUrl = "https://github.com/owner/App/pull/31", updatedAt = At(5) });
            w.Item(CursorRegistry.PullRequestPrefix + "github.com/owner/App::no-request", new { prUrl = (string?)null, updatedAt = At(5) });
            w.Item(CursorRegistry.PullRequestPrefix + "github.com/owner/App::nobody", new { prUrl = "https://github.com/owner/App/pull/32", updatedAt = At(5) });
            object Repo(string path, int minute) => new { name = "x", trackedGitRepos = new[] { new { repoPath = path, branches = new[] { new { branchName = "topic", lastInteractionAt = At(minute) } } } } };
            w.Header("chat-earlier", Repo("D:/src/app", 1));
            w.Header("chat-later", Repo("D:/src/app", 2));
            w.Header("chat-elsewhere", Repo("D:/src/other", 3));
        });
        await _f.Sync();
        var trees = _f.Index.GetAgentWorktrees();
        Assert.Equal(28, trees.Count);
        Assert.Equal((T, "d:/src/app", (string?)null), (trees[0].CreatedAt!.Value, trees[0].RepoPathKey, trees[0].Branch));
        // 25 are kept. The last entry has no folder any more, so 2 of 27 folders can be deleted by Cursor at any time.
        Assert.Equal(["t0", "t1"], trees.Where(t => t.DeletionRisk is not null).Select(t => t.PathKey[(t.PathKey.LastIndexOf('/') + 1)..]).Order());
        var p = Assert.Single(_f.Index.GetPullRequests());
        Assert.Equal((31, "topic", "owner/App", _f.Index.FindConversation(AgentIds.Cursor, "chat-later")), (p.Number, p.Branch, p.Repository, p.ConversationId));
        long version = _f.Index.Version;
        await _f.Sync();
        Assert.Equal(version, _f.Index.Version);
    }

    [Fact]
    public async Task Opening_a_closed_database_creates_no_side_files()
    {
        Simple("chat-wal", "question", "answer");
        using (var c = _f.Open()) { using var k = c.CreateCommand(); k.CommandText = "PRAGMA journal_mode"; Assert.Equal("wal", k.ExecuteScalar()); }
        var before = Directory.GetFiles(_f.Storage);
        Assert.Equal([_f.Database], before);
        Assert.True(_f.Source.Probe().Found);
        await _f.Sync();
        _f.Source.GetLiveSessions();
        Assert.Equal(before, Directory.GetFiles(_f.Storage));
        Assert.Single(_f.Chats);
    }

    [Fact]
    public async Task Running_Cursor_is_read_through_its_log_and_only_after_a_commit()
    {
        Simple("chat-a", "question");
        _f.Running = true;
        using var live = _f.Open();
        CursorFixture.Run(live, "PRAGMA wal_autocheckpoint=0; INSERT INTO ItemTable VALUES('x','y')");
        var w = new CursorRows(live);
        w.Header("chat-b", new { name = "b" }, T.AddDays(1));
        w.Part("chat-b", 0, "u1");
        w.Bubble("chat-b", "u1", User("only in the log"));
        await _f.Sync();
        Assert.Equal(["only in the log"], _f.Texts("chat-b"));

        // Our own read must not look like a change, else every report starts the next sync.
        var stamp = CursorSource.DatabaseStamp(_f.Database, true);
        long version = _f.Index.Version;
        await _f.SyncChanged(_f.Storage);
        Assert.Equal((stamp, version), (CursorSource.DatabaseStamp(_f.Database, true), _f.Index.Version));

        w.Part("chat-b", 0, "u1", "a1");
        w.Bubble("chat-b", "a1", Says("an answer"));
        w.Header("chat-b", new { name = "b" }, T.AddDays(1), T.AddDays(1).AddMinutes(1));
        Assert.NotEqual(stamp, CursorSource.DatabaseStamp(_f.Database, true));
        await _f.SyncChanged(_f.Storage);
        Assert.Equal(["only in the log", "an answer"], _f.Texts("chat-b"));
    }

    [Fact]
    public async Task Cancelled_first_sync_continues_without_gaps_or_doubles()
    {
        _f.Write(w =>
        {
            for (int i = 0; i < 300; i++)
            {
                var id = $"chat-{i:000}";
                w.Header(id, new { name = id }, T.AddMinutes(i));
                w.Part(id, 0, [.. Enumerable.Range(0, 60).Select(n => (object)("b" + n))]);
                for (int n = 0; n < 60; n++) w.Bubble(id, "b" + n, n == 0 ? User("question " + i) : Edit($"D:/src/app/f{n}.cs", T));
            }
        });
        var source = new CursorSource(_f.Paths) { IsCursorRunning = () => false, Now = () => _f.Now, Workers = 1 };
        var index = _f.Index.ForAgent(AgentIds.Cursor);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        _f.Index.ConversationsChanged += _ => stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => source.SyncAsync(index, SyncRequest.Everything, null, stop.Token));
        int part = _f.Chats.Count;
        Assert.InRange(part, 1, 299);
        Assert.Equal("chat-299", _f.Chats[0].SourceId); // the newest come first
        // Not a full request, but the old chats must still arrive.
        await source.SyncAsync(index, new(false, [], []), null, TestContext.Current.CancellationToken);
        Assert.Equal(300, _f.Chats.Count);
        Assert.Equal(300 * 59, _f.Index.GetEdits("d:/src/app", []).Sum(e => e.Count));
    }

    [Fact]
    public async Task Old_database_without_a_list_of_chats_is_reported_and_transcripts_still_work()
    {
        _f.CreateDatabase(headers: false);
        Assert.Contains("too old", _f.Source.Probe().Detail);
        _f.Transcript("d-src-app", "lost-chat", CursorFixture.Ask("hello"));
        await _f.Sync();
        Assert.Equal(["hello"], _f.Texts("lost-chat"));
    }

    [Fact]
    public async Task Nothing_installed_is_no_error()
    {
        Assert.False(_f.Source.Probe().Found);
        await _f.Sync();
        Assert.Empty(_f.Chats);
        Assert.Empty(_f.Source.GetLiveSessions());
    }

    [Fact]
    public void Every_statement_uses_an_index()
    {
        _f.CreateDatabase();
        using var c = _f.Open();
        foreach (var (sql, plan) in Plans(c)) Assert.All(plan, p => Assert.StartsWith("SEARCH ", p));
    }

    internal static IEnumerable<(string Sql, List<string> Plan)> Plans(Microsoft.Data.Sqlite.SqliteConnection c)
    {
        foreach (var sql in CursorSql.All)
        {
            using var k = c.CreateCommand();
            k.CommandText = "EXPLAIN QUERY PLAN " + sql;
            foreach (var p in (string[])["$key", "$from", "$to"]) if (sql.Contains(p)) k.Parameters.AddWithValue(p, "x");
            using var r = k.ExecuteReader();
            var plan = new List<string>();
            while (r.Read()) plan.Add(r.GetString(3));
            Assert.NotEmpty(plan);
            yield return (sql, plan);
        }
    }

    [Fact]
    public async Task Live_sessions_need_a_running_Cursor_and_a_recent_change()
    {
        _f.Now = T.AddMinutes(12);
        _f.Write(w =>
        {
            w.Header("chat-busy", new { name = "busy", workspaceIdentifier = Window("D:/src/app") }, T, T.AddMinutes(11));
            w.Detail("chat-busy", new { status = "generating" });
            w.Header("chat-waits", new { name = "waits" }, T, T.AddMinutes(8));
            w.Detail("chat-waits", new { status = "completed" });
            w.Header("chat-old", new { name = "old" }, T, T.AddMinutes(1));
        });
        Assert.Empty(_f.NewSource().GetLiveSessions());
        _f.Running = true;
        Assert.Equal([("chat-busy", true, "D:\\src\\app"), ("chat-waits", false, null)], _f.NewSource().GetLiveSessions().Select(s => (s.SourceId, s.Busy, s.Folder)));
        await Task.CompletedTask;
    }
}
