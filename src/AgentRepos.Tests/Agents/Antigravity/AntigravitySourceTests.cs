using System.Text;
using AgentRepos.Core;
using AgentRepos.Core.Agents;
using AgentRepos.Core.Agents.Antigravity;
using AgentRepos.Core.Model;
using AgentRepos.Core.Storage;
using static AgentRepos.Tests.Agents.Antigravity.AntigravityFixture;
using static AgentRepos.Tests.Agents.Antigravity.ConversationDb;

namespace AgentRepos.Tests.Agents.Antigravity;

public sealed class AntigravitySourceTests : IDisposable
{
    const string Folder = "D:\\src\\app";
    static readonly string A = Id(1), B = Id(2);
    readonly AntigravityFixture _f = new();
    public void Dispose() => _f.Dispose();

    static PbWriter Raw(string title = "First chat", DateTimeOffset? created = null) => new PbWriter().Text(1, title).Time(7, created ?? T0)
        .Msg(9, Workspace("file:///d%3A/src/app", "file:///D:/src/app", "main", "https://someone:secret@example.com/me/app.git"));

    void Chat()
    {
        _f.Summary(A, raw: Raw());
        _f.Conversation(A).User(0, "please add a frobnicator").Assistant(1, "I start now", Tokens(100, 5000, 40, call: "r1"))
            .Run(2, "git checkout -b feat/frob", "Command exited with code 0.\nSwitched to a new branch 'feat/frob'\n")
            .Tool(3, "edit_file", """{"Path":"D:/src/app/Frob.cs","Edits":[{"Old":"a"}]}""")
            .Run(4, "git commit -am frob", "Command exited with code 0.\n[feat/frob 1a2b3c4] frob\n")
            .Assistant(5, "The frobnicator works", Tokens(50, 6000, 10, call: "r2"));
    }

    // ---------- first sync ----------

    [Fact]
    public void First_sync_reads_head_messages_tools_and_git_facts()
    {
        Chat();
        _f.Sync();
        var c = _f.Row(A);
        Assert.Equal(("First chat", Folder, "main", T0), (c.Title, c.Folder, c.Branch, c.StartedAt));
        Assert.Equal((1, 2, TokenCoverage.Recorded, false), (c.UserMessages, c.AssistantMessages, c.Coverage, c.Archived));
        Assert.Equal(At(5).AddMilliseconds(500), c.LastActiveAt);
        Assert.Equal(["please add a frobnicator", "I start now", "run_command: git checkout -b feat/frob", "edit_file: D:/src/app/Frob.cs", "run_command: git commit -am frob", "The frobnicator works"], _f.Texts(A));
        Assert.Equal([MessageRole.User, MessageRole.Assistant, MessageRole.Tool, MessageRole.Tool, MessageRole.Tool, MessageRole.Assistant], _f.Messages(A).Select(m => m.Role));

        var branch = Assert.Single(_f.Store.GetRefActions());
        Assert.Equal((GitVerb.BranchCreate, "feat/frob", "d:/src/app", true, true), (branch.Verb, branch.Branch, branch.FolderKey, branch.Confirmed, branch.Succeeded));
        Assert.Equal("feat/frob", Assert.Single(_f.Store.GetCommitClaims(["1a2b3c4000000000000000000000000000000000"])).Branch);
        Assert.Equal(1, Assert.Single(_f.Store.GetEdits("d:/src/app", [])).Count);
        Assert.Equal(1, Assert.Single(_f.Store.GetSessions("d:/src/app", [])).Count);
        var link = Assert.Single(_f.Store.GetBranchLinks());
        Assert.Equal(("main", "d:/src/app", BranchRelation.StartedOn), (link.Branch, link.RepoPathKey, link.Relation));
        // Search finds what a person or the agent wrote, not thinking, settings or tool output.
        Assert.Equal(2, _f.Store.Search("frobnicator", new(), 10).Count);
        foreach (var hidden in (string[])["thinking", "settings", "Switched"]) Assert.Empty(_f.Store.Search(hidden, new(), 10));
    }

    [Fact]
    public void Tokens_come_from_answers_and_checkpoints_and_thinking_is_not_added_again()
    {
        _f.Conversation(A).Assistant(0, "x", Tokens(100, 5000, 40, call: "r1"))
            .Raw(1, 23, Done, new PbWriter().Time(1, At(1)).Msg(9, Tokens(7, 70, 3, call: "r2")).ToArray(), new PbWriter().Msg(30, new PbWriter().Text(1, "checkpoint text")).ToArray())
            .Assistant(2, "cleared, but the counts are still there", Tokens(1, 2, 3, call: "r3"), Cleared);
        _f.Sync();
        Assert.Equal(new TokenSum(108, 0, 5072, 46), _f.Row(A).Tokens);
        Assert.DoesNotContain(_f.Texts(A), t => t.Contains("checkpoint"));
    }

    [Fact]
    public void Model_name_is_learned_from_the_model_calls()
    {
        _f.Conversation(A).Assistant(0, "x", Tokens(1, 1, 1, 1533)).Assistant(1, "y", Tokens(1, 1, 1, 1600))
            .Sql("INSERT INTO gen_metadata VALUES(0,$1,0)", new PbWriter().Msg(1, new PbWriter().Num(3, 1600).Text(19, "example-id")).ToArray())
            .Sql("INSERT INTO gen_metadata VALUES(1,$1,0)", new PbWriter().Msg(1, new PbWriter().Num(3, 1533).Text(19, "other-id").Text(21, "Example 4 (High)")).ToArray());
        _f.Sync();
        Assert.Equal("example-id", _f.Row(A).Model);
        // The number stays known when a later conversation has no record with the name.
        _f.Restart();
        _f.Conversation(B).Assistant(0, "x", Tokens(1, 1, 1, 1533));
        _f.Sync();
        Assert.Equal("Example 4 (High)", _f.Row(B).Model);
    }

    [Fact]
    public void System_text_and_hidden_context_are_left_out_and_a_tool_is_listed_once()
    {
        _f.Conversation(A).User(0, "hello").Raw(1, 101, Done, null, new PbWriter().Msg(114, new PbWriter().Text(1, "system text")).ToArray())
            .Raw(2, 90, Done, null, new PbWriter().Msg(103, new PbWriter().Text(1, "hidden context")).ToArray())
            .Assistant(3, null).Tool(4, "call_mcp_tool", """{"ServerName":"demo","ToolName":"lookup","Arguments":"{}"}""").Tool(5, "update_steps", """{"steps":[1]}""");
        _f.Sync();
        Assert.Equal(["hello", "call_mcp_tool: demo/lookup", "update_steps"], _f.Texts(A));
    }

    [Fact]
    public void User_text_can_be_in_parts_and_comments_on_a_document_belong_to_it()
    {
        _f.Conversation(A)
            .Raw(0, 14, Cleared, null, new PbWriter().Msg(19, new PbWriter().Msg(3, new PbWriter().Text(1, "first ")).Msg(3, new PbWriter().Text(1, "second"))).ToArray())
            .Raw(1, 14, Done, null, new PbWriter().Msg(19, new PbWriter().Msg(7, new PbWriter().Text(1, "file:///D:/x/plan.md").Text(4, "make it shorter"))).ToArray())
            .Raw(2, 14, Done, null, new PbWriter().Msg(19, new PbWriter().Msg(9, new PbWriter().Text(1, "image"))).ToArray());
        _f.Sync();
        Assert.Equal(["first second", "make it shorter"], _f.Texts(A));
        Assert.Equal("first second", _f.Row(A).Title);
    }

    [Fact]
    public void A_remote_url_is_stored_without_its_login()
    {
        Assert.Equal("https://example.com/me/app.git", ConversationSummary.WithoutLogin("https://someone:secret@example.com/me/app.git"));
        Assert.Equal("https://example.com/me/app@2", ConversationSummary.WithoutLogin("https://example.com/me/app@2"));
        Assert.Equal("git@example.com:me/app.git", ConversationSummary.WithoutLogin("git@example.com:me/app.git"));
        Chat();
        _f.Sync();
        _f.Store.MapConversations([new("r", [], "https://example.com/me/app")]);
        Assert.Single(_f.Store.GetConversations(new("r"), 0, 10));
    }

    // ---------- later syncs ----------

    [Fact]
    public void A_repeated_sync_changes_nothing()
    {
        Chat();
        _f.Summary(B, "Encrypted chat");
        _f.Encrypted(B);
        _f.Sync();
        var before = _f.Store.Version;
        _f.Sync();
        _f.Restart();
        _f.Sync();
        _f.Sync(new(false, [], [_f.DbPath(A), _f.DbPath(A) + "-wal", Path.Combine(_f.Home(App), "conversation_summaries.db")]));
        _f.Sync(new(false, [Path.Combine(_f.Home(App), "conversations")], []));
        Assert.Equal(before, _f.Store.Version);
    }

    [Fact]
    public void An_append_reads_only_the_new_steps()
    {
        Chat();
        _f.Sync();
        // An old step that was emptied later must not replace the imported text.
        _f.Conversation(A).ClearTool(2, "run_command").Raw(0, 14, Cleared, new PbWriter().Time(1, At(0)).ToArray(), null)
            .User(6, "one more thing").Tool(7, "write_file", """{"Content":"x","Path":"D:\\src\\app\\Frob.cs"}""");
        _f.Sync(new(false, [], [_f.DbPath(A) + "-wal"]));
        Assert.Equal(["please add a frobnicator", "I start now", "run_command: git checkout -b feat/frob"], _f.Texts(A)[..3]);
        Assert.Equal(["one more thing", "write_file: D:\\src\\app\\Frob.cs"], _f.Texts(A)[6..]);
        Assert.Equal(2, Assert.Single(_f.Store.GetEdits("d:/src/app/frob.cs", [])).Count);
        Assert.Equal(1, Assert.Single(_f.Store.GetSessions("d:/src/app", [])).Count);
        Assert.Equal(new TokenSum(150, 0, 11000, 50), _f.Row(A).Tokens);
    }

    [Fact]
    public void A_partial_sync_reads_only_the_named_conversation()
    {
        _f.Conversation(A).User(0, "one");
        _f.Conversation(B).User(0, "two");
        _f.Sync(new(false, [], [_f.DbPath(B).ToUpperInvariant(), _f.Dir["home/.gemini/other/" + A + ".db"]]));
        Assert.Equal(["two"], _f.Texts(B));
        Assert.Null(_f.Store.FindConversation(AgentIds.Antigravity, A));
    }

    [Fact]
    public void An_unfinished_step_is_read_again_and_counted_once()
    {
        const string edit = """{"TargetFile":"D:/src/app/a.cs"}""", command = "git worktree add -b feat/x ../wt";
        _f.Summary(A, raw: Raw());
        _f.Conversation(A).Assistant(0, "I st", status: 8).Run(1, command, "", Running).Tool(2, "write_to_file", edit, status: Running).Assistant(3, "later step");
        _f.Sync();
        Assert.Empty(_f.Store.GetEdits("d:/src/app", []));
        Assert.Null(Assert.Single(_f.Store.GetRefActions()).Succeeded);
        _f.Conversation(A).Assistant(0, "I started").Run(1, command, "Command exited with code 0.\nPreparing worktree (new branch 'feat/x')\n").Tool(2, "write_to_file", edit);
        _f.Sync();
        _f.Conversation(A).User(4, "thanks");
        _f.Sync();
        Assert.Equal(["I started", "later step"], _f.Messages(A).Where(m => m.Role == MessageRole.Assistant).Select(m => m.Text));
        Assert.Equal(1, Assert.Single(_f.Store.GetEdits("d:/src/app", [])).Count);
        var add = Assert.Single(_f.Store.GetRefActions());
        Assert.Equal((true, true, "d:/src/wt"), (add.Succeeded, add.Confirmed, add.PathKey));
    }

    [Fact]
    public void A_step_that_is_emptied_before_it_was_seen_finished_keeps_its_text()
    {
        _f.Conversation(A).Run(0, "git push", "", Running).User(1, "x");
        _f.Sync();
        _f.Conversation(A).ClearTool(0, "run_command");
        _f.Sync();
        Assert.Equal("run_command: git push", _f.Texts(A)[0]);
    }

    sealed class Collect(List<SyncProgress> list) : IProgress<SyncProgress> { public void Report(SyncProgress value) { lock (list) list.Add(value); } }

    [Fact]
    public async Task Progress_reaches_the_total()
    {
        for (int i = 1; i <= 5; i++) _f.Conversation(Id(i)).User(0, "x");
        _f.Encrypted(Id(6));
        var seen = new List<SyncProgress>();
        await _f.Source.SyncAsync(_f.Index, SyncRequest.Everything, new Collect(seen), TestContext.Current.CancellationToken);
        Assert.Equal((0, 6), (seen[0].Done, seen[0].Total));
        Assert.Equal(6, seen.Max(p => p.Done));
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public void A_rewritten_conversation_is_read_again_from_the_start(bool shorter)
    {
        Chat();
        _f.Sync();
        if (shorter) _f.Conversation(A).Sql("DELETE FROM steps WHERE idx>1"); // the user went back to an earlier message
        else { File.Delete(_f.DbPath(A)); _f.Conversation(A, trajectory: "t2").User(0, "another text").Run(1, "ls").Run(2, "ls").Run(3, "ls").Run(4, "ls").Run(5, "ls").Run(6, "ls"); }
        _f.Sync();
        string[] expected = shorter ? ["please add a frobnicator", "I start now"] : ["another text", "run_command: ls"];
        Assert.Equal(expected, _f.Texts(A)[..2]);
        Assert.Equal(shorter ? 2 : 7, _f.Texts(A).Length);
        Assert.Empty(_f.Store.GetRefActions());
        Assert.Empty(_f.Store.GetEdits("d:/src/app", []));
        Assert.Equal(1, Assert.Single(_f.Store.GetSessions("d:/src/app", [])).Count);
    }

    [Fact]
    public void Steps_that_were_replaced_after_going_back_are_found_by_their_time()
    {
        Chat();
        _f.Sync();
        // Same number of steps and more, but step 5 is another one.
        _f.Conversation(A).Raw(5, 15, Done, new PbWriter().Time(1, At(100)).ToArray(), new PbWriter().Msg(20, new PbWriter().Text(1, "another way")).ToArray()).User(6, "good");
        _f.Sync();
        Assert.Equal(["another way", "good"], _f.Texts(A)[5..]);
    }

    [Fact]
    public async Task Cancel_and_continue_gives_the_same_result()
    {
        _f.Summary(A, raw: Raw());
        var db = _f.Conversation(A);
        AntigravityFixture.Sql(_f.DbPath(A), c =>
        {
            for (int i = 0; i < 9000; i++)
            {
                var meta = new PbWriter().Time(1, At(i));
                var payload = new PbWriter();
                if (i % 3 == 0) { meta.Msg(9, Tokens(1, 2, 3, call: "r" + i)); payload.Msg(20, new PbWriter().Text(1, "answer " + i)); }
                else meta.Msg(4, new PbWriter().Text(2, "edit_file").Text(3, """{"Path":"D:/src/app/a.cs"}"""));
                Exec(c, "INSERT INTO steps(idx, step_type, status, metadata, step_payload) VALUES($1,$2,3,$3,$4)", i, i % 3 == 0 ? 15 : 132, meta.ToArray(), payload.ToArray());
            }
        });
        int rounds = 0;
        while (true)
        {
            using var stop = new CancellationTokenSource();
            _f.Restart();
            try { await _f.Source.SyncAsync(new StopAfter(_f.Index, 1, stop), SyncRequest.Everything, null, stop.Token); break; }
            catch (OperationCanceledException) { rounds++; }
        }
        Assert.InRange(rounds, 3, 10);
        Assert.Equal((9000, 3000), (_f.Messages(A).Count, _f.Row(A).AssistantMessages));
        Assert.Equal(6000, Assert.Single(_f.Store.GetEdits("d:/src/app", [])).Count);
        Assert.Equal(1, Assert.Single(_f.Store.GetSessions("d:/src/app", [])).Count);
        Assert.Equal(new TokenSum(3000, 0, 6000, 9000), _f.Row(A).Tokens);
    }

    /// <summary>Cancels after a number of commits.</summary>
    sealed class StopAfter(IAgentIndex inner, int commits, CancellationTokenSource stop) : IAgentIndex
    {
        public FileCursor? GetCursor(string path) => inner.GetCursor(path);
        public IReadOnlyDictionary<string, FileCursor> GetCursors(string pathPrefix) => inner.GetCursors(pathPrefix);
        public string? GetState(string key) => inner.GetState(key);
        public void Commit(ImportBatch batch) { inner.Commit(batch); if (--commits == 0) stop.Cancel(); }
    }

    // ---------- damaged data ----------

    [Fact]
    public void Damaged_records_are_skipped()
    {
        byte[] garbage = [0xff, 0xff, 0xff, 0x07, 0x99, 0x00, 0x12, 0x7f];
        _f.Conversation(A).User(0, "good").Raw(1, 14, Done, garbage, garbage).Raw(2, 132, Done, garbage, garbage).Raw(3, 15, Done, null, null)
            .Tool(4, "edit_file", """{"Path":"D:/src/app/a.cs","Edits":[""").Raw(5, 999, 77, garbage, null)
            .Raw(6, 14, Done, new PbWriter().Msg(1, new PbWriter().Num(1, long.MaxValue)).ToArray(), new PbWriter().Msg(19, new PbWriter().Text(2, "impossible time")).ToArray())
            .Assistant(7, "also good");
        _f.Sync();
        Assert.Equal(["good", "edit_file", "impossible time", "also good"], _f.Texts(A));
    }

    [Fact]
    public void A_damaged_database_does_not_stop_the_others_and_is_not_tried_again_until_it_changes()
    {
        _f.Dir.Write($"home/.gemini/antigravity/conversations/{A}.db", "this is not a database, but it is long enough to look like one".PadRight(5000));
        _f.Conversation(B).User(0, "fine");
        _f.Dir.Write("home/.gemini/antigravity/conversation_summaries.db", "neither is this".PadRight(5000));
        _f.Sync();
        Assert.Equal(["fine"], _f.Texts(B));
        var before = _f.Store.Version;
        _f.Sync();
        Assert.Equal(before, _f.Store.Version);
        File.Delete(_f.DbPath(A));
        _f.Conversation(A).User(0, "repaired");
        _f.Sync();
        Assert.Equal(["repaired"], _f.Texts(A));
    }

    // ---------- other programs' files ----------

    static string[] SideFiles(string folder) => [.. Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Where(f => f.EndsWith("-wal") || f.EndsWith("-shm"))];

    [Fact]
    public void Reading_databases_in_WAL_mode_creates_no_files()
    {
        Chat();
        _f.SearchText(B, App, [(0, "x")], []);
        _f.Encrypted(B);
        foreach (var p in (string[])[_f.DbPath(A), Path.Combine(_f.Home(App), "conversation_summaries.db")])
            Assert.Equal((2, 2), (File.ReadAllBytes(p)[18], File.ReadAllBytes(p)[19])); // the header says WAL
        var before = Directory.GetFileSystemEntries(_f.Home(App), "*", SearchOption.AllDirectories);
        Assert.Empty(SideFiles(_f.Home(App)));
        _f.Sync();
        _ = _f.Source.GetLiveSessions();
        Assert.Equal(before, Directory.GetFileSystemEntries(_f.Home(App), "*", SearchOption.AllDirectories));
        Assert.Equal(6, _f.Texts(A).Length);
    }

    [Fact]
    public void Data_in_a_live_log_is_read_and_a_log_without_index_file_leaves_no_trace()
    {
        _f.Conversation(A).User(0, "saved");
        var copy = _f.Dir["copy.wal"];
        using (var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_f.DbPath(A)};Pooling=False"))
        {
            c.Open();
            Exec(c, "PRAGMA wal_autocheckpoint=0");
            Exec(c, "INSERT INTO steps(idx, step_type, status, step_payload) VALUES(1,15,3,$1)", new PbWriter().Msg(20, new PbWriter().Text(1, "in the log")).ToArray());
            _f.Sync();
            Assert.Equal(["saved", "in the log"], _f.Texts(A));
            using var from = new FileStream(_f.DbPath(A) + "-wal", FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var to = File.Create(copy);
            from.CopyTo(to);
        }
        // As after a crash: the log is there, the index file is not.
        _f.Conversation(B).User(0, "saved");
        File.Move(copy, _f.DbPath(B) + "-wal");
        _f.Sync();
        Assert.Equal(["saved"], _f.Texts(B));
        Assert.Equal([_f.DbPath(B) + "-wal"], SideFiles(_f.Home(App)));
    }

    // ---------- cleared steps ----------

    [Fact]
    public void Cleared_steps_get_their_arguments_and_results_from_the_transcript()
    {
        _f.Summary(A, raw: Raw());
        _f.Conversation(A).Assistant(0, "two calls", status: Cleared).ClearTool(1, "edit_file").ClearTool(2, "run_command").Assistant(3, null, status: Cleared).ClearTool(4, "run_command").ClearTool(5, "write_file")
            .Assistant(6, null).Run(7, "git push -u origin feat/x");
        _f.Transcript(A, "transcript_full.jsonl", Ide, // the files of an app conversation can be in the folder of the IDE
            "not json",
            """{"step_index":4,"type":"RUN_COMMAND","status":"DONE","content":"Command exited with code 0.\n[detached HEAD 5a6b7c8d] late\n"}""", // lines are not always in order
            """{"step_index":0,"type":"PLANNER_RESPONSE","status":"DONE","tool_calls":[{"name":"run_command","args":{"CommandLine":"git worktree add -b feat/x ../wt","WaitMsBeforeAsync":"5000"}},{"name":"edit_file","args":{"Path":"\"D:/src/app/b.cs\""}}]}""",
            """{"step_index":1,"type":"GENERIC","status":"DONE","content":"ok"}""",
            """{"step_index":2,"type":"RUN_COMMAND","status":"DONE","content":"Command exited with code 0.\nPreparing worktree (new branch 'feat/x')\n"}""",
            """{"step_index":3,"type":"PLANNER_RESPONSE","status":"DONE","tool_calls":[{"name":"run_command","args":{"CommandLine":"git commit -m late"}},{"name":"write_file","args":{"Path":"D:/src/app/failed.cs"}}]}""");
        _f.Transcript(A, "transcript.jsonl", Ide,
            """{"step_index":4,"type":"RUN_COMMAND","status":"DONE","content":"must not replace the full text"}""",
            """{"step_index":5,"type":"GENERIC","status":"ERROR","content":"no"}""",
            """{"step_index":6,"type":"PLANNER_RESP""");
        _f.Sync();
        Assert.Equal(["two calls", "edit_file: D:/src/app/b.cs", "run_command: git worktree add -b feat/x ../wt", "run_command: git commit -m late", "write_file: D:/src/app/failed.cs", "run_command: git push -u origin feat/x"], _f.Texts(A));
        var add = Assert.Single(_f.Store.GetRefActions());
        Assert.Equal(("feat/x", "d:/src/wt", true), (add.Branch, add.PathKey, add.Confirmed));
        Assert.Null(Assert.Single(_f.Store.GetCommitClaims(["5a6b7c8d00000000000000000000000000000000"])).Branch);
        Assert.Equal(1, Assert.Single(_f.Store.GetEdits("d:/src/app", [])).Count);
    }

    // ---------- several stores ----------

    [Fact]
    public void An_encrypted_conversation_shows_the_text_of_the_search_index()
    {
        _f.Summary(A, raw: Raw("Old chat"));
        _f.Encrypted(A);
        _f.Encrypted(A, Ide);
        _f.SearchText(A, App, [(0, "Grüße – suche das Frobnicator"), (4, "danke")], [(1, "Ich sehe 日本語"), (5, "fertig")]);
        _f.Summary(B, raw: Raw("No text"));
        _f.Encrypted(B);
        _f.Sync();
        Assert.Equal(["Grüße – suche das Frobnicator", "Ich sehe 日本語", "danke", "fertig"], _f.Texts(A));
        Assert.Equal([MessageRole.User, MessageRole.Assistant, MessageRole.User, MessageRole.Assistant], _f.Messages(A).Select(m => m.Role));
        Assert.Contains("search index", _f.Row(A).Note);
        Assert.Contains("only Antigravity can open", _f.Row(B).Note);
        Assert.Equal((TokenCoverage.NotRecorded, TokenCoverage.NotRecorded), (_f.Row(A).Coverage, _f.Row(B).Coverage));
        Assert.Equal(2, _f.Store.CountConversations(new()));
        Assert.Equal(2, _f.Store.GetSessions("d:/src/app", []).Count);

        // Antigravity converts the file: now the database counts.
        _f.Conversation(A).User(0, "Grüße – suche das Frobnicator").Assistant(1, "Ich sehe 日本語", Tokens(1, 1, 1));
        _f.Sync();
        Assert.Equal(2, _f.Texts(A).Length);
        Assert.Equal((null, TokenCoverage.Recorded), (_f.Row(A).Note, _f.Row(A).Coverage));
    }

    [Fact]
    public void A_conversation_without_any_file_is_shown_from_the_list()
    {
        _f.Summary(A, "Only listed", workspaces: """["file:///d%3A/src/app"]""");
        _f.Sync();
        Assert.Equal(("Only listed", Folder), (_f.Row(A).Title, _f.Row(A).Folder));
        Assert.NotNull(_f.Row(A).Note);
    }

    [Fact]
    public void The_same_conversation_in_two_stores_counts_once()
    {
        _f.Conversation(A).User(0, "new home").Run(1, "ls", cwd: Folder);
        _f.Conversation(A, Ide).User(0, "old home").Run(1, "ls", cwd: Folder);
        _f.Conversation(B, Ide).User(0, "only here");
        _f.Sync();
        Assert.Equal("new home", _f.Texts(A)[0]);
        Assert.Equal("only here", _f.Texts(B)[0]);
        Assert.Equal(1, Assert.Single(_f.Store.GetSessions("d:/src/app", [])).Count);
    }

    [Fact]
    public void The_lists_are_merged_and_the_row_with_details_wins()
    {
        _f.Summary(A, raw: Raw("With details"), modifiedText: "0001-01-01 00:00:00+00:00");
        _f.Summary(A, "Without details", Cli, modified: T0.AddDays(1));
        _f.Summary(B, preview: "  First line of the chat\nsecond line", store: Cli, workspaces: """["file:///d%3A/src/other","file://D:/src/app"]""", modifiedText: "2026-12-02 08:47:35.2508407+00:00");
        _f.Conversation(A).User(0, "x");
        _f.Conversation(B, Cli).User(0, "x");
        _f.Sync();
        Assert.Equal(("With details", Folder), (_f.Row(A).Title, _f.Row(A).Folder));
        Assert.Equal(("First line of the chat", "D:\\src\\other"), (_f.Row(B).Title, _f.Row(B).Folder));
        Assert.Equal(2, _f.Row(B).LastActiveAt!.Value.Day);
        Assert.Equal(2, _f.Store.GetSessions("d:/src", []).Count);
    }

    [Fact]
    public void A_conversation_that_is_not_listed_gets_its_head_from_its_database()
    {
        _f.Conversation(A).User(0, "first line\nmore").Sql("INSERT INTO trajectory_metadata_blob VALUES('main',$1)", new PbWriter().Msg(1, Workspace("file:///D:/src/app", null, "dev")).Time(2, T0).ToArray());
        _f.Sync();
        var c = _f.Row(A);
        Assert.Equal(("first line", Folder, "dev", T0), (c.Title, c.Folder, c.Branch, c.StartedAt));
    }

    // ---------- subagents and forks ----------

    [Fact]
    public void A_subagent_belongs_to_its_parent()
    {
        Chat();
        _f.Summary(B, agent: "research", parent: A, depth: 1, raw: new PbWriter().Time(7, T0).Msg(17, new PbWriter().Text(5, A).Num(17, 1)
            .Msg(8, new PbWriter().Text(1, "research").Text(2, "Find the bug").Text(5, "agent/x").Text(6, "file:///d%3A/wt/x"))));
        _f.Conversation(B).User(0, "text of the parent agent").Assistant(1, "found it", Tokens(1000, 0, 5, call: "s1")).Tool(2, "edit_file", """{"Path":"D:/wt/x/a.cs"}""");
        _f.Sync();
        var root = _f.Store.FindConversation(AgentIds.Antigravity, A);
        var child = Assert.Single(_f.Store.GetSubagents(root!.Value));
        Assert.Equal((B, "Find the bug", 0, 1), (child.SourceId, child.Title, child.UserMessages, child.AssistantMessages));
        Assert.Equal(MessageRole.Notice, _f.Store.GetMessages(child.Id, true, 0, 1)[0].Role);
        Assert.Equal(root, Assert.Single(_f.Store.GetEdits("d:/wt/x", [])).ConversationId);
        Assert.Equal(1150, _f.Row(A).Tokens.Input);
        Assert.Equal(("agent/x", "d:/wt/x"), (Assert.Single(_f.Store.GetAgentWorktrees()).Branch, _f.Store.GetAgentWorktrees()[0].PathKey));
    }

    [Fact]
    public void A_fork_does_not_repeat_the_tokens_and_the_work_of_its_parent()
    {
        Chat();
        // Antigravity copies the steps with their times and response ids.
        _f.Summary(B, raw: Raw("Fork", At(10)).Text(24, A), modified: At(20));
        _f.Conversation(B).User(0, "please add a frobnicator").Assistant(1, "I start now", Tokens(100, 5000, 40, call: "r1"))
            .Run(2, "git checkout -b feat/frob", "Command exited with code 0.\nSwitched to a new branch 'feat/frob'\n").Tool(3, "edit_file", """{"Path":"D:/src/app/Frob.cs"}""")
            .User(11, "try it in another way").Assistant(12, "ok", Tokens(3, 3, 3, call: "r9")).Tool(13, "edit_file", """{"Path":"D:/src/app/Other.cs"}""");
        _f.Sync();
        Assert.Equal(new TokenSum(153, 0, 11003, 53), Assert.Single(_f.Store.GetAgentTotals(T0)).Tokens);
        Assert.Equal(new TokenSum(3, 0, 3, 3), _f.Row(B).Tokens);
        Assert.Equal(_f.Row(A).Id, Assert.Single(_f.Store.GetRefActions()).ConversationId);
        Assert.Equal(_f.Row(A).Id, Assert.Single(_f.Store.GetEdits("d:/src/app/frob.cs", [])).ConversationId);
        Assert.Equal(_f.Row(B).Id, Assert.Single(_f.Store.GetEdits("d:/src/app/other.cs", [])).ConversationId);
        Assert.Equal(7, _f.Texts(B).Length);
    }

    [Fact]
    public void A_fork_keeps_the_work_when_its_parent_is_gone()
    {
        _f.Summary(B, raw: Raw("Fork", At(10)).Text(24, A), modified: At(20));
        _f.Conversation(B).Assistant(0, "x", Tokens(5, 5, 5, call: "r1")).Run(1, "git checkout -b feat/frob").User(11, "go on");
        _f.Sync();
        Assert.Single(_f.Store.GetRefActions());
        Assert.Equal(5, _f.Row(B).Tokens.Input);
    }

    // ---------- commands ----------

    [Theory]
    [InlineData("git push", 0, true)] [InlineData("git push", 1, false)] [InlineData("git push; dotnet test", 1, null)] [InlineData("git push", null, null)] [InlineData("git add . && git push", 128, null)]
    public void Success_is_only_stated_when_the_exit_code_belongs_to_the_command(string command, int? exit, bool? ok) => Assert.Equal(ok, ToolOutput.Succeeded(command, exit));

    [Fact]
    public void Exit_code_and_facts_of_older_commands_and_of_cut_output()
    {
        byte[] Old(string output, int? exit) { var w = new PbWriter().Msg(21, new PbWriter().Text(1, output)); if (exit is { } e) w.Num(6, e); return new PbWriter().Msg(28, w).ToArray(); }
        byte[] Meta(string command) => new PbWriter().Time(1, T0).Msg(4, new PbWriter().Text(2, "run_command").Text(3, $$"""{"CommandLine":"{{command}}","Cwd":"D:/wt/one"}""")).ToArray();
        var full = _f.Dir.Write($"home/.gemini/antigravity/brain/{A}/.system_generated/steps/3/output.txt", "many lines\n[main 7777777] long output\n");
        var foreign = _f.Dir.Write("home/other/output.txt", "[main 8888888] not a file of Antigravity\n");
        _f.Conversation(A).Raw(0, 21, Done, Meta("git push"), Old("[main 1234567] x", 0)).Raw(1, 21, Done, Meta("git push -f"), Old("", 1)).Raw(2, 21, Done, Meta("git push origin main"), Old("", null))
            .Run(3, "git commit -am long", "Command exited with code 0.\nThe tool's output was truncated", outputFile: "file:///" + full.Replace('\\', '/'))
            .Run(4, "git commit -am other", "Command exited with code 0.\nThe tool's output was truncated", outputFile: "file:///" + foreign.Replace('\\', '/'));
        _f.Sync();
        Assert.Equal([true, false, null], _f.Store.GetCommitActions(T0.AddDays(-1), T0.AddDays(1)).Where(a => a.Verb == GitVerb.Push).OrderBy(a => a.Command.Length).Select(a => a.Succeeded));
        Assert.Single(_f.Store.GetCommitClaims(["1234567000000000000000000000000000000000"]));
        Assert.Single(_f.Store.GetCommitClaims(["7777777000000000000000000000000000000000"]));
        Assert.Empty(_f.Store.GetCommitClaims(["8888888000000000000000000000000000000000"]));
        Assert.Equal(3, Assert.Single(_f.Store.GetSessions("d:/wt/one", [])).Count);
    }

    [Fact]
    public void Commit_lines_count_only_in_the_output_of_commands()
    {
        _f.Conversation(A).Tool(0, "read_file", """{"Path":"D:/x/old-log.txt"}""", "[main 1111111] from a log file\n").Run(1, "./release.ps1", "Command exited with code 0.\n[main 2222222] by a script\n");
        _f.Sync();
        Assert.Empty(_f.Store.GetCommitClaims(["1111111000000000000000000000000000000000"]));
        Assert.Single(_f.Store.GetCommitClaims(["2222222000000000000000000000000000000000"]));
        Assert.False(ToolOutput.HasCommitLine("[string 12345] [a b] x"u8));
    }

    [Fact]
    public void A_new_pull_request_is_linked()
    {
        _f.Conversation(A).Run(0, "gh pr create --head feat/x --title t --body b", "Command exited with code 0.\nhttps://github.com/me/app/pull/42\n").Run(1, "gh pr list", "https://github.com/me/app/pull/7");
        _f.Sync();
        var p = Assert.Single(_f.Store.GetPullRequests());
        Assert.Equal((42, "me/app", "feat/x", "https://github.com/me/app/pull/42"), (p.Number, p.Repository, p.Branch, p.Url));
    }

    [Fact]
    public void Relative_paths_and_own_documents()
    {
        _f.Summary(A, raw: Raw());
        _f.Conversation(A).Tool(0, "edit_file", """{"Path":"sub/a.cs"}""").Tool(1, "write_file", $$"""{"Path":"{{_f.Home(App).Replace('\\', '/')}}/brain/{{A}}/task.md"}""").Tool(2, "edit_file", """{"Path":"D:/src/app/failed.cs"}""", status: Failed);
        _f.Sync();
        Assert.Equal(1, Assert.Single(_f.Store.GetEdits("d:/src/app/sub/a.cs", [])).Count);
        Assert.Equal(1, Assert.Single(_f.Store.GetEdits("d:/src/app", [])).Count);
        Assert.Empty(_f.Store.GetEdits(PathNorm.Key(_f.Home(App)), []));
    }

    [Theory]
    [InlineData("curl -u me@example.com https://example.com", "curl -u [e-mail] https://example.com")]
    [InlineData("curl -H \"Authorization: Bearer abcdefghijklmnop.qrst\"", "curl -H \"Authorization: Bearer [hidden]\"")]
    [InlineData("tool --password hunter22 --user me", "tool --password [hidden] --user me")]
    [InlineData("connect Server=x;Password=hunter22;Pooling=false", "connect Server=x;Password=[hidden];Pooling=false")]
    [InlineData("git clone https://me:hunter22@example.com/a.git", "git clone https://me:[hidden]@example.com/a.git")]
    [InlineData("npm i demo@1.2.3 && git clone git@example.com:me/a.git", "npm i demo@1.2.3 && git clone git@example.com:me/a.git")]
    [InlineData("check the token count and --token-limit $n", "check the token count and --token-limit $n")]
    public void Secrets_in_command_lines_are_hidden(string command, string shown)
    {
        Assert.Equal(shown, Private.Hide(command));
        Assert.Equal("run_command: " + shown, new ToolArgs(command, command, null, null).Describe("run_command"));
    }

    [Fact]
    public void A_git_command_is_stored_without_an_address()
    {
        _f.Conversation(A).Run(0, "git -c user.email=me@example.com commit -m x", cwd: "D:/wt/@me@example.com");
        _f.Sync();
        var a = Assert.Single(_f.Store.GetCommitActions(T0.AddDays(-1), T0.AddDays(1)));
        Assert.DoesNotContain("example", a.Command);
        Assert.Equal("d:/wt/@me@example.com", a.FolderKey);
    }

    // ---------- quota, live sessions, worktrees ----------

    [Fact]
    public void The_newest_quota_error_gives_the_reset_time()
    {
        _f.Conversation(A).Error(0, "Individual quota reached. Resets in 1h0m0s.").Error(5, "Individual quota reached. Please upgrade. Resets in 4h32m10s.").Error(6, "The model produced an invalid tool call.");
        _f.Sync();
        var q = Assert.Single(Assert.Single(_f.Store.GetAgentTotals(T0)).Quota);
        Assert.Equal((true, At(5), At(5) + new TimeSpan(4, 32, 10)), (q.LimitReached, q.AsOf, q.ResetsAt));
        Assert.Equal([MessageRole.Notice, MessageRole.Notice, MessageRole.Notice], _f.Messages(A).Select(m => m.Role));
        Assert.True(ToolOutput.IsQuotaReached("Quota reached. Resets in 2d3h.", out var wait));
        Assert.Equal(new TimeSpan(2, 3, 0, 0), wait);
    }

    sealed class FixedClock(DateTimeOffset now) : TimeProvider { public override DateTimeOffset GetUtcNow() => now; }

    [Fact]
    public void Only_recent_conversations_of_a_running_program_are_live()
    {
        var now = DateTimeOffset.UtcNow;
        _f.Summary(Id(1), "busy", modified: now.AddMinutes(-30), status: "CASCADE_RUN_STATUS_RUNNING");
        _f.Summary(Id(2), "forgotten", modified: now.AddHours(-6), status: "CASCADE_RUN_STATUS_RUNNING", active: true);
        _f.Summary(Id(3), "waits", modified: now.AddMinutes(-2));
        _f.Summary(Id(4), "old", modified: now.AddMinutes(-30));
        _f.Summary(Id(5), "helper", modified: now, active: true, parent: Id(1), depth: 1);
        _f.Summary(Id(6), "written now", modified: now.AddMinutes(-40));
        _f.Conversation(Id(6)).User(0, "x");
        var live = new AntigravitySource(_f.Paths) { OwnerRuns = () => true, Clock = new FixedClock(now) }.GetLiveSessions();
        Assert.Equal([("written now", false), ("waits", false), ("busy", true)], live.Select(l => (l.Title!, l.Busy)));
        Assert.Empty(new AntigravitySource(_f.Paths) { OwnerRuns = () => false }.GetLiveSessions());
    }

    [Fact]
    public void Worktrees_in_the_folder_of_Antigravity_are_listed()
    {
        var admin = _f.Dir["app/.git/worktrees/task1"].Replace('\\', '/');
        _f.Dir.Write("app/.git/worktrees/task1/HEAD", "ref: refs/heads/agent/task1\n");
        var path = Path.GetDirectoryName(_f.Dir.Write("home/.gemini/antigravity/worktrees/app/task1/.git", $"gitdir: {admin}\n"))!;
        Directory.CreateDirectory(_f.Dir["home/.gemini/antigravity/worktrees/empty"]);
        _f.Summary(A, "in the worktree", workspaces: $"[\"file:///{path.Replace('\\', '/')}\"]");
        _f.Sync();
        var w = Assert.Single(_f.Store.GetAgentWorktrees());
        Assert.Equal((PathNorm.Key(path), "agent/task1", PathNorm.Key(_f.Dir["app"]), (long?)_f.Row(A).Id), (w.PathKey, w.Branch, w.RepoPathKey, w.ConversationId));
    }

    [Fact]
    public void Probe_watches_and_polled_files()
    {
        Assert.False(_f.Source.Probe().Found);
        _f.Sync();
        Assert.Empty(_f.Source.GetLiveSessions());
        Chat();
        Assert.Equal(new(true, _f.Home(App)), _f.Source.Probe());
        Assert.DoesNotContain(_f.Source.Watches, w => w.Recursive || w.Path.Contains("brain"));
        Assert.Contains(_f.DbPath(A) + "-wal", _f.Source.PolledFiles);
    }

    [Fact]
    public void Byte_offsets_that_do_not_fit_are_skipped()
    {
        var body = Encoding.UTF8.GetBytes("äö-end");
        Assert.Equal([(1, "ä"), (2, "ö-end")], SearchIndexText.Slice("[[1,0],[2,2]]"u8, body));
        Assert.Empty(SearchIndexText.Slice("[[1,0],[2,99]]"u8, body));
        Assert.Empty(SearchIndexText.Slice("[[1,"u8, body));
        Assert.Empty(SearchIndexText.Slice("{}"u8, body));
    }
}
