using AgentRepos.Core;
using AgentRepos.Core.Agents;
using AgentRepos.Core.Agents.Codex;
using AgentRepos.Core.Model;
using AgentRepos.Core.Storage;
using Microsoft.Data.Sqlite;
using static AgentRepos.Tests.Agents.Codex.CodexFixture;

namespace AgentRepos.Tests.Agents.Codex;

public sealed class CodexSourceTests : IDisposable
{
    readonly CodexFixture _f = new();
    public void Dispose() => _f.Dispose();

    static readonly string A = Id(1), B = Id(2), C = Id(3);

    /// <summary>One thread with a question, a branch, an edit, a commit and an answer.</summary>
    void Work(string id = "", double updated = 5)
    {
        if (id.Length == 0) id = A;
        Append(_f.RolloutPath(id), Meta(id, "main"), Tokens(Usage(100, 60, 10), Usage(100, 60, 10), 1), Tokens(Usage(300, 200, 25), Usage(200, 140, 15), 2));
        _f.Thread(id, name: "Add a widget", title: "please add a widget", branch: "codex/widget", remote: "https://me:secret@example.com/me/app.git", tokens: 325, updated: updated);
        _f.Items(id, 1, User("please add a widget"), new { type = "reasoning", summary = new[] { "hidden thought" }, content = Array.Empty<string>() },
            Command("git switch -c codex/widget", "Switched to a new branch 'codex/widget'\n"), Edit(@"D:\src\app\widget.cs"),
            Command("git commit -qam widget; git log -1", "[codex/widget 1a2b3c4] widget\n secretoutput"), Agent("The widget works."));
    }

    // ---------- first sync ----------

    [Fact]
    public async Task First_sync_reads_the_conversation_with_its_work()
    {
        Work();
        await _f.Sync();
        var r = _f.Row(A);
        Assert.Equal(("Add a widget", @"D:\src\app", "main", "model-x"), (r.Title, r.Folder, r.Branch, r.Model));
        Assert.Equal((T, T.AddMinutes(5), false), (r.StartedAt, r.LastActiveAt, r.Archived));
        Assert.Equal((1, 1, TokenCoverage.Recorded, null), (r.UserMessages, r.AssistantMessages, r.Coverage, r.Note));
        Assert.Equal(new TokenSum(100, 0, 200, 25), r.Tokens);
        Assert.Equal([(MessageRole.User, "please add a widget"), (MessageRole.Tool, "shell: git switch -c codex/widget"), (MessageRole.Tool, @"edit: D:\src\app\widget.cs"),
            (MessageRole.Tool, "shell: git commit -qam widget; git log -1"), (MessageRole.Assistant, "The widget works.")], _f.Messages(A));
        Assert.Equal(["https://example.com/me/app.git"], _f.Query("SELECT remote_url FROM conversation"));

        var create = Assert.Single(_f.Store.GetRefActions());
        Assert.Equal((GitVerb.BranchCreate, "codex/widget", "d:/src/app", true, true), (create.Verb, create.Branch, create.FolderKey, create.Confirmed, create.Succeeded));
        Assert.Equal((T.AddMilliseconds(180_000), T.AddMilliseconds(182_000)), (create.StartedAt, create.EndedAt));
        Assert.Equal("codex/widget", Assert.Single(_f.Store.GetCommitClaims(["1a2b3c4d5e6f7a8b9c0d1a2b3c4d5e6f7a8b9c0d"])).Branch);
        Assert.Equal(1, Assert.Single(_f.Store.GetEdits("d:/src/app", [])).Count);
        // The rollout tells the branch at the start, the thread list the last one.
        Assert.Equal([("main", BranchRelation.StartedOn), ("codex/widget", BranchRelation.Interacted)], _f.Store.GetBranchLinks().Select(l => (l.Branch, l.Relation)).OrderBy(l => l.Relation));
    }

    [Fact]
    public async Task Search_finds_text_of_the_conversation_but_no_tool_output_and_no_reasoning()
    {
        Work();
        await _f.Sync();
        Assert.Equal(2, _f.Store.Search("widget", new(), 10).Count);
        Assert.Empty(_f.Store.Search("secretoutput", new(), 10));
        Assert.Empty(_f.Query("SELECT 1 FROM message WHERE text LIKE '%secretoutput%' OR text LIKE '%hidden thought%' OR text LIKE '%not stored%'"));
    }

    [Fact]
    public async Task Approval_reviews_are_left_out_also_when_their_label_is_wrong()
    {
        Work();
        _f.Thread(B, source: Guardian, title: "review", threadSource: "subagent");
        _f.Thread(C, source: """{"subagent":{"other":"guardian"},"x":1}""", threadSource: "guardian_review");
        _f.Items(B, 1, Agent("approved"));
        await _f.Sync();
        Assert.Equal([A], _f.Query("SELECT source_id FROM conversation"));
        Assert.Equal((ThreadKind.Main, null), CodexTables.Classify("exec"));
    }

    [Fact]
    public async Task Title_falls_back_to_the_cleaned_first_message()
    {
        _f.Thread(A, title: "# Files mentioned by the user:\n\n## a.txt: D:/a.txt\n\n## My request:\n\n  fix the parser\nand more");
        _f.Thread(B, title: "", first: "\nfirst line\nsecond line");
        _f.Thread(C, title: new string('a', 300));
        await _f.Sync();
        Assert.Equal(["fix the parser", "first line", new string('a', 119) + "…"], _f.Query("SELECT title FROM conversation ORDER BY source_id"));
    }

    [Fact]
    public async Task The_highest_database_number_is_used()
    {
        using var f = new CodexFixture("state_12.sqlite");
        Exec(Path.Combine(f.Home, "state_5.sqlite"), "CREATE TABLE threads(id TEXT)");
        f.Thread(A, name: "new database");
        await f.Sync();
        Assert.Equal("new database", Assert.Single(f.Query("SELECT title FROM conversation")));
        Assert.Contains(f.Source.PolledFiles, p => p.EndsWith("state_12.sqlite-wal", StringComparison.Ordinal));
        Assert.True(f.Source.Probe().Found);
        Assert.False(new CodexSource(new(f.Dir["nobody"], "", "")).Probe().Found);
    }

    // ---------- incremental ----------

    [Fact]
    public async Task Repeated_sync_changes_nothing()
    {
        Work();
        await _f.Sync();
        long version = _f.Store.Version;
        var before = _f.Dump();
        await _f.Sync();
        await _f.Sync(full: false);
        Assert.Equal((version, before), (_f.Store.Version, _f.Dump()));
    }

    [Fact]
    public async Task Append_adds_only_the_new_records()
    {
        Work();
        Work(B, 3);
        await _f.Sync();
        Append(_f.RolloutPath(A), Tokens(Usage(1000, 800, 50), Usage(700, 600, 25), 8));
        _f.Items(A, 7, User("now a second widget"), Edit(@"D:\src\app\widget.cs"), Command("dir"));
        _f.Touch(A, 9);
        await _f.Sync(full: false);
        Assert.Equal(8, _f.Messages(A).Count);
        Assert.Equal(new TokenSum(200, 0, 800, 50), _f.Row(A).Tokens);
        Assert.Equal(["d:/src/app|4", "d:/src/app/widget.cs|2"], _f.Query($"SELECT path_key, count FROM path_use WHERE conversation_id={_f.Conversation(A)} ORDER BY 1"));
        Assert.Equal(T.AddMinutes(9), _f.Row(A).LastActiveAt);
        // The same as one sync over the final data.
        var parts = _f.Dump();
        using (var store = new IndexStore(_f.Dir["other.db"])) await _f.Source.SyncAsync(store.ForAgent(AgentIds.Codex), SyncRequest.Everything, null, TestContext.Current.CancellationToken);
        Assert.Equal(parts, _f.Dump("other.db"));
    }

    [Fact]
    public async Task New_items_are_found_also_when_the_thread_list_did_not_change()
    {
        Work();
        await _f.Sync();
        _f.Items(A, 7, Agent("late answer"));
        await _f.Sync(full: false);
        Assert.Equal((MessageRole.Assistant, "late answer"), _f.Messages(A)[^1]);
    }

    [Fact]
    public async Task Changes_outside_the_data_folder_are_ignored()
    {
        Work();
        await _f.Source.SyncAsync(_f.Index, new(false, [@"D:\src\app"], []), null, TestContext.Current.CancellationToken);
        Assert.Empty(_f.Query("SELECT 1 FROM conversation"));
    }

    [Fact]
    public async Task A_running_item_is_updated_and_counted_once()
    {
        _f.Thread(A, name: "x");
        _f.Items(A, 1, User("go"), Command("git switch -c codex/a", id: "run", status: "inProgress"));
        await _f.Sync();
        var a = Assert.Single(_f.Store.GetRefActions());
        Assert.Equal((null, null, false), (a.Succeeded, a.EndedAt, a.Confirmed));
        // The item is written again with a new "updated_at_ordinal" and its old position.
        _f.Items(A, 3, Command("git switch -c codex/a", "Switched to a new branch 'codex/a'", id: "run"), Agent("ok"));
        Exec(_f.HistoryDb, "UPDATE thread_items SET rollout_ordinal=2 WHERE item_id='run'");
        await _f.Sync(full: false);
        a = Assert.Single(_f.Store.GetRefActions());
        Assert.Equal((true, true), (a.Succeeded, a.Confirmed));
        Assert.Equal(["go", "shell: git switch -c codex/a", "ok"], _f.Messages(A).Select(m => m.Text));
        Assert.Equal(["2"], _f.Query("SELECT count FROM path_use"));   // the folder of the thread and one command
        // A complete item that comes again does not count again.
        _f.Items(A, 5, Command("git switch -c codex/a", "Switched to a new branch 'codex/a'", id: "run"));
        Exec(_f.HistoryDb, "UPDATE thread_items SET rollout_ordinal=2 WHERE item_id='run'");
        await _f.Sync(full: false);
        Assert.Equal(["2"], _f.Query("SELECT count FROM path_use"));
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Rewritten_history_is_read_again(bool longer)
    {
        Work();
        await _f.Sync();
        Exec(_f.HistoryDb, "DELETE FROM thread_items");
        object[] items = [User("another question"), Edit(@"D:\src\app\other.cs"), Agent("another answer")];
        _f.Items(A, longer ? 20 : 1, items);
        _f.Touch(A, 9);
        await _f.Sync(full: false);
        Assert.Equal(["another question", @"edit: D:\src\app\other.cs", "another answer"], _f.Messages(A).Select(m => m.Text));
        Assert.Empty(_f.Store.Search("widget", new(), 10));
        Assert.Equal(["d:/src/app|1", "d:/src/app/other.cs|1"], _f.Query("SELECT path_key, count FROM path_use ORDER BY 1"));
        Assert.Empty(_f.Store.GetRefActions());
    }

    [Fact]
    public async Task A_sync_that_is_cancelled_at_any_batch_continues_without_damage()
    {
        // One thread that needs many batches, and small ones around it.
        for (int t = 1; t <= 12; t++)
        {
            Append(_f.RolloutPath(Id(t)), Meta(Id(t)), Tokens(Usage(100 * t, 50, 10), Usage(100 * t, 50, 10)));
            _f.Thread(Id(t), name: "thread " + t, updated: t);
            _f.Items(Id(t), 1, [.. Enumerable.Range(0, t == 6 ? 9000 : 300).Select(i => (i % 3) switch { 0 => User($"question {i}"), 1 => Edit($@"D:\src\app\f{i % 10}.cs"), _ => Command($"git switch -c b{i}", id: $"call{i}") })]);
        }
        await _f.Sync();
        var expected = _f.Dump();
        Assert.Contains("question 8997", expected);
        for (int stop = 1; stop <= 6; stop++)
        {
            using var f = new CancelledIndex(_f, stop);
            for (int i = 0; i < 40 && !await f.TrySync(); i++) { }
            Assert.True(f.Interrupted > 0);
            Assert.Equal(expected, f.Dump());
        }
    }

    /// <summary>A second index over the same data. Every sync is cancelled after some commits, until one is complete.</summary>
    sealed class CancelledIndex : IAgentIndex, IDisposable
    {
        readonly TestFolder _dir = new();
        readonly CodexFixture _source;
        readonly int _commits;
        readonly IndexStore _store;
        readonly IAgentIndex _inner;
        CancellationTokenSource _stop = new();
        int _left;
        public int Interrupted;

        public CancelledIndex(CodexFixture source, int commits)
        {
            (_source, _commits) = (source, commits);
            _store = new(_dir["index.db"]);
            _inner = _store.ForAgent(AgentIds.Codex);
        }

        public async Task<bool> TrySync()
        {
            _stop = new();
            _left = _commits;
            try { await _source.Source.SyncAsync(this, SyncRequest.Everything, null, _stop.Token); return true; }
            catch (OperationCanceledException) { Interrupted++; return false; }
        }

        public FileCursor? GetCursor(string path) => _inner.GetCursor(path);
        public IReadOnlyDictionary<string, FileCursor> GetCursors(string pathPrefix) => _inner.GetCursors(pathPrefix);
        public string? GetState(string key) => _inner.GetState(key);
        public void Commit(ImportBatch batch) { _inner.Commit(batch); if (Interlocked.Decrement(ref _left) == 0) _stop.Cancel(); }

        public string Dump()
        {
            _store.Dispose();
            File.Copy(_dir["index.db"], _source.Dir["copy.db"], true);
            return _source.Dump("copy.db");
        }

        public void Dispose() { _store.Dispose(); _dir.Dispose(); }
    }

    // ---------- damaged data ----------

    [Fact]
    public async Task Damaged_records_are_skipped()
    {
        Append(_f.RolloutPath(A), Meta(A), "{ not json \"type\":\"token_count\"", Tokens(Usage(100, 60, 10), Usage(100, 60, 10)), "", "[1,2]", "null",
            """{"type":"event_msg","payload":{"type":"token_count","info":{"total_token_usage":"x"}}}""", """{"type":"event_msg","payload":{"type":"token_count","info":7}}""", new string('z', 3_000_000));
        File.AppendAllText(_f.RolloutPath(A), Tokens(Usage(900, 0, 90), Usage(800, 0, 80)));   // no line end: still being written
        _f.Thread(A, name: "x");
        _f.Items(A, 1, User("before"), "{ broken", "{\"type\":\"agentMessage\",\"text\":\"cut", "[]", """{"type":"agentMessage","text":5}""", """{"type":"agentMessage","text":"\ud800"}""", """{"type":"commandExecution","command":null,"commandActions":{},"cwd":3}""",
            """{"type":"fileChange","changes":[1,{"path":null},{"kind":"add"}],"status":[]}""", """{"type":"userMessage","content":[null,{"type":"text"}]}""", """{"type":"somethingNew","text":"unknown"}""", Agent("after"));
        await _f.Sync();
        Assert.Equal(["before", "after"], _f.Messages(A).Where(m => m.Role < MessageRole.Tool).Select(m => m.Text));
        Assert.Equal(new TokenSum(40, 0, 60, 10), _f.Row(A).Tokens);
        File.AppendAllText(_f.RolloutPath(A), "\n");
        _f.Projection(A, new FileInfo(_f.RolloutPath(A)).Length, 12);
        await _f.Sync(full: false);
        Assert.Equal(new TokenSum(840, 0, 60, 90), _f.Row(A).Tokens);
    }

    [Fact]
    public async Task Damaged_attachments_and_sources_are_skipped()
    {
        Work();
        _f.Thread(B, source: "{ broken", name: "still a conversation");
        Attach("1", A, "worktree", "{ broken");
        Attach("2", A, "worktree", """{"root":7}""");
        Attach("3", A, "pull_request", """{"url":"no url"}""");
        Attach("4", A, "worktree", """{"root":"D:/wt/ok","sourceCwd":"D:/src/app"}""");
        await _f.Sync();
        Assert.Equal("d:/wt/ok", Assert.Single(_f.Store.GetAgentWorktrees()).PathKey);
        Assert.Equal("still a conversation", _f.Row(B).Title);
    }

    // ---------- subagents ----------

    [Fact]
    public async Task A_subagent_belongs_to_its_parent_and_does_not_count_inherited_tokens()
    {
        Work();
        _f.Thread(B, source: Json(new { subagent = new { thread_spawn = new { parent_thread_id = A, depth = 1 } } }), title: "please add a widget", nickname: "Hume", agentPath: "/root/check_tests", tokens: 600);
        Exec(_f.StateDb, "INSERT INTO thread_spawn_edges VALUES($1,$2,'open')", A, B);
        // The second header is the one of the parent. The first count has the 325 tokens of the parent in it.
        Append(_f.RolloutPath(B), Meta(B, "codex/sub"), Meta(A, "wrong"), Tokens(Usage(500, 290, 35), Usage(200, 90, 10)), Tokens(Usage(560, 330, 40), Usage(60, 40, 5)));
        _f.Items(B, 1, Edit(@"D:\src\app\test.cs"), Agent("tests are fine"));
        await _f.Sync();
        long root = _f.Conversation(A);
        var sub = Assert.Single(_f.Store.GetSubagents(root));
        Assert.Equal(("Hume: check_tests", "codex/sub", 1), (sub.Title, sub.Branch, sub.AssistantMessages));
        Assert.Equal([$"{B}|130|130|15"], _f.Query($"SELECT c.source_id, sum(input), sum(cache_read), sum(output) FROM usage u JOIN conversation c ON c.id=u.conversation_id WHERE c.source_id='{B}'"));
        Assert.Equal((root, 2), _f.Store.GetEdits("d:/src/app", []).Select(e => (e.ConversationId, e.Count)).Single());
        Assert.Equal(1, _f.Store.GetAgentTotals(T).Single().Conversations);
    }

    [Fact]
    public async Task The_instruction_of_the_parent_agent_is_not_a_message_of_the_user()
    {
        Work();
        _f.Thread(B, source: Json(new { subagent = new { thread_spawn = new { parent_thread_id = A, depth = 1 } } }), nickname: "Hume");
        Exec(_f.StateDb, "INSERT INTO thread_spawn_edges VALUES($1,$2,'open')", A, B);
        _f.Items(B, 1, User("check the zebra tests"), Agent("all fine"), User("typed in the app", clientId: "c1"));
        await _f.Sync();
        Assert.Equal(["3|Message from the parent agent: check the zebra tests", "1|all fine", "0|typed in the app"],
            _f.Query($"SELECT m.role, m.text FROM message m JOIN conversation c ON c.id=m.conversation_id WHERE c.source_id='{B}' ORDER BY m.seq"));
        Assert.Equal(1, Assert.Single(_f.Store.GetSubagents(_f.Conversation(A))).UserMessages);
        Assert.Empty(_f.Store.Search("zebra", new(), 10));
        // In a conversation of the user the id can be missing.
        Assert.Equal(MessageRole.User, _f.Messages(A)[0].Role);
    }

    [Fact]
    public async Task A_code_review_gets_its_parent_from_the_rollout()
    {
        Work();
        _f.Thread(B, source: """{"subagent":"review"}""");
        Append(_f.RolloutPath(B), Meta(B, parent: A));
        _f.Items(B, 1, Agent("no findings"));
        await _f.Sync();
        Assert.Equal("Code review", Assert.Single(_f.Store.GetSubagents(_f.Conversation(A))).Title);
    }

    // ---------- databases of a running program ----------

    [Fact]
    public async Task Reading_leaves_no_files_beside_a_database_in_wal_mode()
    {
        Work();
        string[] Files() => [.. Directory.EnumerateFiles(_f.Home, "*", SearchOption.AllDirectories).Order()];
        foreach (var db in (string[])[_f.StateDb, _f.HistoryDb])
        {
            Assert.Equal([2, 2], File.ReadAllBytes(db).AsSpan(18, 2).ToArray());   // WAL mode
            Assert.False(File.Exists(db + "-wal") || File.Exists(db + "-shm"));
        }
        var before = Files();
        string Hash() => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(_f.StateDb)));
        var hash = Hash();
        await _f.Sync();
        await _f.Sync(full: false);
        _ = _f.Source.GetLiveSessions();
        Assert.Single(_f.Query("SELECT 1 FROM conversation"));
        Assert.Equal(before, Files());
        Assert.Equal(hash, Hash());
    }

    [Fact]
    public async Task Data_in_the_log_of_an_open_database_is_seen()
    {
        Work();
        using var codex = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _f.StateDb, Pooling = false }.ToString());
        codex.Open();
        Exec(codex, "PRAGMA wal_autocheckpoint=0; UPDATE threads SET name='only in the log', updated_at_ms=updated_at_ms+1");
        Assert.True(new FileInfo(_f.StateDb + "-wal").Length > 0);
        await _f.Sync();
        Assert.Equal("only in the log", _f.Row(A).Title);
        Exec(codex, "UPDATE threads SET name='second change', updated_at_ms=updated_at_ms+1");   // the writer is not blocked
        await _f.Sync(full: false);
        Assert.Equal("second change", _f.Row(A).Title);
    }

    [Fact]
    public async Task An_older_thread_list_with_fewer_columns_is_read()
    {
        using var f = new CodexFixture();
        Exec(f.StateDb, "DROP TABLE threads; DROP TABLE thread_attachments; DROP TABLE thread_spawn_edges");
        Exec(f.StateDb, "CREATE TABLE threads(id TEXT PRIMARY KEY, rollout_path TEXT, created_at INTEGER, updated_at INTEGER, source TEXT, cwd TEXT, title TEXT)");
        Exec(f.StateDb, "INSERT INTO threads VALUES($1,$2,$3,$4,'cli',$5,'old one')", A, f.RolloutPath(A), Ms() / 1000, Ms(3) / 1000, @"D:\src\app");
        f.Items(A, 1, Agent("hello"));
        await f.Sync();
        Assert.Equal(("old one", T.AddMinutes(3), TokenCoverage.NotRecorded), (f.Row(A).Title, f.Row(A).LastActiveAt, f.Row(A).Coverage));
        Assert.NotNull(f.Row(A).Note);
    }

    // ---------- split threads ----------

    static readonly string S1 = Id(101), S2 = Id(102);

    [Fact]
    public async Task A_split_thread_joins_its_files_up_to_the_point_of_the_edit()
    {
        Append(_f.RolloutPath(A), Meta(A), Tokens(Usage(100, 0, 10), Usage(100, 0, 10)));
        Append(_f.RolloutPath(A, S1, 10), Meta(A, "later", new { thread_id = A, end_ordinal_exclusive = 3 }), Tokens(Usage(150, 0, 20), Usage(50, 0, 10)));
        Compress(_f.RolloutPath(A));
        _f.Thread(A, name: "split", path: @"\\?\" + _f.RolloutPath(A, S1, 10), tokens: 170);
        _f.Items(A, 1, User("question"), Agent("answer"), User("cut off"), Edit(@"D:\src\app\cut.cs"));
        _f.Items(S1, 3, User("edited question"), Agent("new answer"));
        await _f.Sync();
        Assert.Equal(["question", "answer", "edited question", "new answer"], _f.Messages(A).Select(m => m.Text));
        // The work of the part that was cut off was done nevertheless.
        Assert.Equal(1, Assert.Single(_f.Store.GetEdits("d:/src/app", [])).Count);
        Assert.Equal((170, "main"), (_f.Row(A).Tokens.Total, _f.Row(A).Branch));
        _f.Items(S1, 5, Agent("one more"));
        await _f.Sync(full: false);
        Assert.Equal(["question", "answer", "edited question", "new answer", "one more"], _f.Messages(A).Select(m => m.Text));
    }

    [Fact]
    public async Task A_thread_that_was_started_again_shows_the_earlier_version_first()
    {
        Append(_f.RolloutPath(A), Meta(A));
        _f.Thread(A, name: "x");
        _f.Items(A, 1, User("first try"), Edit(@"D:\src\app\a.cs"));
        await _f.Sync();
        Append(_f.RolloutPath(A, S2, 20), Meta(A));
        _f.Items(S2, 0, User("second try"), Agent("done"));
        Exec(_f.StateDb, "UPDATE threads SET rollout_path=$2, updated_at_ms=updated_at_ms+1 WHERE id=$1", A, _f.RolloutPath(A, S2, 20));
        await _f.Sync(full: false);
        Assert.Equal(["first try", @"edit: D:\src\app\a.cs", "The conversation was started again here. The text above is an earlier version.", "second try", "done"], _f.Messages(A).Select(m => m.Text));
        Assert.Equal(1, Assert.Single(_f.Store.GetEdits("d:/src/app", [])).Count);
    }

    // ---------- tokens ----------

    [Fact]
    public async Task Compression_of_a_file_is_not_a_change_and_the_packed_file_is_read()
    {
        Work();
        Work(B);
        Compress(_f.RolloutPath(B));
        await _f.Sync();
        Assert.Equal(new TokenSum(100, 0, 200, 25), _f.Row(B).Tokens);
        Compress(_f.RolloutPath(A));
        long version = _f.Store.Version;
        await _f.Sync();
        Assert.Equal(version, _f.Store.Version);
        // Codex unpacks the file when the thread continues.
        File.WriteAllBytes(_f.RolloutPath(A), Unpack(_f.RolloutPath(A) + ".zst"));
        Append(_f.RolloutPath(A), Tokens(Usage(400, 200, 30), Usage(100, 0, 5)));
        _f.Items(A, 7, Agent("more"));
        await _f.Sync(full: false);
        Assert.Equal(new TokenSum(200, 0, 200, 30), _f.Row(A).Tokens);
    }

    static byte[] Unpack(string file)
    {
        using var z = new System.IO.Compression.ZstandardStream(File.OpenRead(file), System.IO.Compression.CompressionMode.Decompress);
        using var m = new MemoryStream();
        z.CopyTo(m);
        return m.ToArray();
    }

    [Fact]
    public async Task Tokens_are_counted_per_day_and_over_a_restart_of_the_counter()
    {
        const double day = 24 * 60;
        Append(_f.RolloutPath(A), Meta(A), Tokens(Usage(100, 0, 10), Usage(100, 0, 10)), Tokens(Usage(100, 0, 10), Usage(100, 0, 10), 5), Tokens(Usage(1000, 0, 100), Usage(900, 0, 90), 20 * day),
            Tokens(Usage(50, 0, 5), Usage(50, 0, 5), 20 * day + 5));
        _f.Thread(A, name: "x", updated: 20 * day);
        _f.Items(A, 1, Agent("x"));
        await _f.Sync();
        var t = _f.Store.GetAgentTotals(T.AddDays(21)).Single();
        Assert.Equal((110 + 990 + 55, 990 + 55), (t.Tokens.Total, t.TokensLast7Days.Total));
    }

    [Fact]
    public async Task The_note_about_missing_tokens_goes_away_with_the_first_count()
    {
        Append(_f.RolloutPath(A), Meta(A));
        _f.Thread(A, name: "x");
        _f.Items(A, 1, User("question"));
        await _f.Sync();
        Assert.Equal(TokenCoverage.NotRecorded, _f.Row(A).Coverage);
        Assert.NotNull(_f.Row(A).Note);
        Append(_f.RolloutPath(A), Tokens(Usage(100, 60, 10), Usage(100, 60, 10)));
        _f.Items(A, 2, Agent("answer"));
        await _f.Sync(full: false);
        Assert.Equal((TokenCoverage.Recorded, null), (_f.Row(A).Coverage, _f.Row(A).Note));
        Assert.Equal([], _f.Query("SELECT 1 FROM conversation WHERE note IS NOT NULL"));
    }

    [Fact]
    public async Task No_login_of_a_web_address_reaches_the_index()
    {
        _f.Thread(A, name: "x");
        _f.Items(A, 1, Command("git push https://me:hunter2@example.com/me/app.git codex/a"), new { type = "mcpToolCall", server = "web", tool = "get", arguments = new { url = "https://me:hunter2@example.com/" } });
        await _f.Sync();
        Assert.Equal(["shell: git push https://***@example.com/me/app.git codex/a", "web.get: https://***@example.com/"], _f.Messages(A).Select(m => m.Text));
        Assert.Equal([$"{(int)GitVerb.Push}|git push https://***@example.com/me/app.git codex/a"], _f.Query("SELECT verb, command FROM git_action"));
    }

    [Fact]
    public async Task A_missing_file_leaves_only_the_total()
    {
        _f.Thread(A, name: "x", tokens: 1234);
        _f.Items(A, 1, Agent("x"));
        await _f.Sync();
        Assert.Equal((1234, TokenCoverage.Partial), (_f.Row(A).Tokens.Total, _f.Row(A).Coverage));
    }

    // ---------- threads that are only in files ----------

    [Fact]
    public async Task Without_history_database_the_items_come_from_the_file()
    {
        using var f = new CodexFixture(history: false);
        f.Thread(A, name: "x");
        string Item(object o) => Line("event_msg", new { type = "item_completed", turn_id = "t", item = o, started_at_ms = Ms(1), completed_at_ms = Ms(2) });
        object WithId(string id, object o) { var n = System.Text.Json.Nodes.JsonNode.Parse(Json(o))!; n["id"] = id; return n; }
        Append(f.RolloutPath(A), Meta(A), Item(WithId("1", User("question"))), Item(Command("git switch -c codex/a", "Switched to a new branch 'codex/a'")), Line("response_item", new { type = "message", role = "developer", content = "injected" }),
            Item(WithId("2", Edit(@"D:\src\app\a.cs"))), Item(WithId("3", Agent("answer"))));
        await f.Sync();
        Assert.Equal(["question", "shell: git switch -c codex/a", @"edit: D:\src\app\a.cs", "answer"], f.Messages(A).Select(m => m.Text));
        Assert.True(Assert.Single(f.Store.GetRefActions()).Confirmed);
        long version = f.Store.Version;
        await f.Sync();
        Assert.Equal(version, f.Store.Version);
        Append(f.RolloutPath(A), Item(WithId("4", Agent("more"))));
        f.Touch(A, 5);
        await f.Sync(full: false);
        Assert.Equal("more", f.Messages(A)[^1].Text);
        Assert.Equal(5, f.Messages(A).Count);
        Assert.Equal(1, Assert.Single(f.Store.GetEdits("d:/src/app", [])).Count);
        // Another content at the start means another file.
        File.Delete(f.RolloutPath(A));
        Append(f.RolloutPath(A), Meta(A, "other"), Item(WithId("5", User("a new beginning"))), Item(WithId("6", Edit(@"D:\src\app\a.cs"))));
        await f.Sync();
        Assert.Equal(["a new beginning", @"edit: D:\src\app\a.cs"], f.Messages(A).Select(m => m.Text));
        Assert.Equal(1, Assert.Single(f.Store.GetEdits("d:/src/app", [])).Count);
    }

    [Fact]
    public async Task An_old_file_with_the_former_record_types_is_read()
    {
        _f.Thread(A, name: "x");
        string Call(string id, string script) => Line("response_item", new { type = "function_call", name = "shell_command", arguments = Json(new { command = script, workdir = @"D:\src\app" }), call_id = id }, 1);
        Append(_f.RolloutPath(A), Meta(A, mode: "legacy"), Line("response_item", new { type = "message", role = "user", content = "injected" }), Line("event_msg", new { type = "user_message", message = "question", images = Array.Empty<string>() }),
            Call("c1", "git worktree add -b codex/a ../a"), Line("response_item", new { type = "function_call_output", call_id = "c1", output = "Exit code: 0\nOutput:\nPreparing worktree (new branch 'codex/a')" }, 2),
            Line("event_msg", new { type = "patch_apply_end", success = true, changes = new Dictionary<string, object> { [@"D:\src\app\a.cs"] = new { type = "update" } } }), Line("event_msg", new { type = "agent_message", message = "answer" }));
        await _f.Sync();
        Assert.Equal(["question", "shell: git worktree add -b codex/a ../a", @"edit: D:\src\app\a.cs", "answer"], _f.Messages(A).Select(m => m.Text));
        var g = Assert.Single(_f.Store.GetRefActions());
        Assert.Equal((GitVerb.WorktreeAdd, "codex/a", "d:/src/a", true, true), (g.Verb, g.Branch, g.PathKey, g.Confirmed, g.Succeeded));
        Assert.Equal((T.AddMinutes(1), T.AddMinutes(2)), (g.StartedAt, g.EndedAt));
        Assert.Equal(1, Assert.Single(_f.Store.GetEdits("d:/src/app", [])).Count);
        // Later Codex converts the thread and puts it in the history database.
        _f.Items(A, 1, User("question"), Agent("answer"));
        await _f.Sync();
        Assert.Equal(["question", "answer"], _f.Messages(A).Select(m => m.Text));
    }

    /// <summary>The app reads a file every few seconds while the agent works, so a command and its result nearly never arrive together.</summary>
    [Theory]
    [InlineData("pwsh tools/new-task.ps1 a", 0, "Preparing worktree (new branch 'feat/a')\nHEAD is now at 1a2b3c4 one", "feat/a|1|1")]
    [InlineData("git worktree add -b \"feat/$name\" ../$name", 0, "Preparing worktree (new branch 'feat/a')", "feat/$name|1|0 feat/a|1|1")]
    [InlineData("git worktree add -b feat/a ../a", 0, "Preparing worktree (new branch 'feat/a')", "feat/a|1|1")]
    [InlineData("git checkout -b feat/a", 128, "fatal: a branch named 'feat/a' already exists", "feat/a|0|0")]
    [InlineData("git commit -qm one; git log -1", 0, "[feat/a 2b3c4d5] one\n", "|1|0")]
    public async Task A_result_that_comes_in_a_later_read_is_the_same_as_in_one_read(string script, int exit, string output, string actions)
    {
        foreach (var (history, packed) in ((bool, bool)[])[(true, false), (false, false), (false, true)])
        {
            using var f = new CodexFixture(history: history);
            f.Thread(A, name: "x");
            string Call(string id, string command) => Line("response_item", new { type = "function_call", name = "shell_command", arguments = Json(new { command, workdir = @"D:\src\app" }), call_id = id }, 1);
            string Result(string id, int code, string text) => Line("response_item", new { type = "function_call_output", call_id = id, output = $"Exit code: {code}\nOutput:\n{text}" }, 2);
            Append(f.RolloutPath(A), Meta(A, mode: "legacy"), Call("never", "git push origin gone"), Call("c1", script));
            await f.Sync();
            Append(f.RolloutPath(A), Call("c2", "dotnet build"), Result("c2", 0, "ok"), Line("response_item", new { type = "function_call_output", call_id = "a plan", output = "ok" }, 2));
            await f.Sync();
            Assert.DoesNotContain(script.Split(' ')[1], string.Join('\n', f.Query("SELECT state FROM file_cursor")));
            Append(f.RolloutPath(A), Result("c1", exit, output));
            if (packed) Compress(f.RolloutPath(A));
            await f.Sync();
            var live = f.Dump();
            using (var once = new IndexStore(f.Dir["once.db"])) await f.Source.SyncAsync(once.ForAgent(AgentIds.Codex), SyncRequest.Everything, null, TestContext.Current.CancellationToken);
            Assert.Equal(f.Dump("once.db"), live);
            Assert.Equal(actions, string.Join(' ', f.Query($"SELECT branch, succeeded, confirmed FROM git_action WHERE verb<>{(int)GitVerb.Push} ORDER BY confirmed, branch")));
            Assert.Equal(output.Contains('[') ? 1 : 0, f.Store.GetCommitClaims(["2b3c4d5e6f7a8b9c0d1a2b3c4d5e6f7a8b9c0d1a"]).Count);
        }
    }

    [Fact]
    public void The_position_in_a_file_from_before_the_open_commands_is_still_valid()
    {
        var s = RolloutState.Parse("1\t2\t3\t4\t5\t6\t7\t8\t2026-12-01\t9\t1\t1\t0\tD:\\src\t1");
        Assert.Equal((1, 8, "2026-12-01", 9, true, "D:\\src", 0), (s.Total[0], s.InDay[3], s.Day, s.LastMs, s.MetaRead, s.Folder, s.Open.Count));
        for (long i = 1; i <= 100; i++) s.Add(i);
        // Commands that never end must not collect
        Assert.Equal((64, 37, 100), (s.Open.Count, RolloutState.Parse(s.ToString()).Open.Min, RolloutState.Parse(s.ToString()).Open.Max));
    }

    [Fact]
    public async Task Voice_segments_are_messages()
    {
        _f.Thread(A, name: "x", threadSource: "realtime_voice");
        _f.Items(A, 5, User("<realtime_delegation><input>do it</input><transcript_delta>user: please do it</transcript_delta></realtime_delegation>"));
        Exec(_f.HistoryDb, "INSERT INTO thread_realtime_items VALUES($1,'v1',2,$2,'transcript_segment',$3)", A, Ms(), Json(new { type = "transcript_segment", role = "user", text = "please do it" }));
        await _f.Sync();
        Assert.Equal([(MessageRole.User, "please do it"), (MessageRole.Notice, "Request from the voice session: do it")], _f.Messages(A));
    }

    // ---------- worktrees and pull requests ----------

    void Attach(string id, string thread, string type, string payload, double minutes = 0) =>
        Exec(_f.StateDb, "INSERT INTO thread_attachments VALUES($1,$2,$3,$1,$4,$5)", id, thread, type, payload, Ms(minutes) / 1000);

    [Fact]
    public async Task The_first_thread_of_a_worktree_is_its_creator()
    {
        Work();
        Work(B);
        Attach("b", B, "worktree", """{"root":"D:\\wt\\one\\app","workspaceRoot":"D:\\wt\\one\\app","sourceCwd":"D:\\src\\app"}""", 30);
        Attach("a", A, "worktree", """{"hostId":"h","managed":false,"root":"d:/wt/one/app/","recovery":{"repository":"D:/src/app","ref":"refs/codex/archives/x"}}""", 10);
        Attach("c", B, "archived_worktree", """{"worktree":{"root":"D:/wt/two/app","sourceCwd":"D:/src/app/sub","sourceGitRoot":"D:/src/app"},"pullRequests":[]}""", 40);
        Attach("d", A, "browser_preview", """{"root":"D:/not/this"}""");
        Attach("p", A, "pull_request", """{"url":"https://example.com/me/app/pull/17","root":null,"headBranch":"codex/widget"}""");
        await _f.Sync();
        var w = _f.Store.GetAgentWorktrees().ToDictionary(x => x.PathKey);
        Assert.Equal(2, w.Count);
        Assert.Equal((_f.Conversation(A), "d:/src/app", T.AddMinutes(10)), (w["d:/wt/one/app"].ConversationId, w["d:/wt/one/app"].RepoPathKey, w["d:/wt/one/app"].CreatedAt));
        // The time of an archive entry is the time of the deletion.
        Assert.Equal((_f.Conversation(B), "d:/src/app", null), (w["d:/wt/two/app"].ConversationId, w["d:/wt/two/app"].RepoPathKey, w["d:/wt/two/app"].CreatedAt));
        var pr = Assert.Single(_f.Store.GetPullRequests());
        Assert.Equal((17, "me/app", "codex/widget"), (pr.Number, pr.Repository, pr.Branch));
        long version = _f.Store.Version;
        await _f.Sync();
        Assert.Equal(version, _f.Store.Version);
    }

    [Fact]
    public async Task The_owner_file_in_the_git_folder_is_used()
    {
        Work();
        _f.Dir.Write("user/.codex/config.toml", $"[mcp]\ngit-worktree-root = \"D:/wrong\"\n[desktop]\n git-worktree-root = '{_f.Dir["wt"]}'\n");
        void Tree(string folder, string admin, string? gitdir = null)
        {
            _f.Dir.Write(folder + "/.git", "gitdir: " + _f.Dir["repo/.git/worktrees/" + admin].Replace('\\', '/') + "\n");
            _f.Dir.Write($"repo/.git/worktrees/{admin}/codex-thread.json", Json(new { version = 1, ownerThreadId = A }));
            _f.Dir.Write($"repo/.git/worktrees/{admin}/gitdir", _f.Dir[gitdir ?? folder + "/.git"] + "\n");
        }
        Tree("user/.codex/worktrees/1a2b/repo", "one");
        Tree("wt/two", "two");
        Tree("wt/copy", "two", "wt/two/.git");   // a copied folder points to the worktree of the original
        await _f.Sync();
        var w = _f.Store.GetAgentWorktrees();
        Assert.Equal(new[] { "user/.codex/worktrees/1a2b/repo", "wt/two" }.Select(p => PathNorm.Key(_f.Dir[p])).Order(), w.Select(x => x.PathKey).Order());
        Assert.All(w, x => Assert.Equal((_f.Conversation(A), PathNorm.Key(_f.Dir["repo"])), (x.ConversationId, x.RepoPathKey)));
    }

    // ---------- rate limits ----------

    static object Limits(double used, long minutes, object? second = null, string id = "codex") => new { limit_id = id, primary = new { used_percent = used, window_minutes = minutes, resets_at = Ms(600) / 1000 }, secondary = second };

    [Fact]
    public async Task Rate_limits_are_named_by_the_length_and_the_newest_record_wins()
    {
        // The older record is in the file that changed last.
        Append(_f.RolloutPath(A), Meta(A), Tokens(Usage(1, 0, 1), Usage(1, 0, 1), 1, Limits(90, 300, new { used_percent = 80.0, window_minutes = 10080, resets_at = Ms(900) / 1000 })));
        Append(_f.RolloutPath(B), Meta(B), Tokens(Usage(1, 0, 1), Usage(1, 0, 1), 30, Limits(4, 10080)), Tokens(Usage(1, 0, 1), Usage(1, 0, 1), 40, new { limit_id = "premium", primary = (object?)null, secondary = (object?)null }));
        _f.Thread(A, updated: 50);
        await _f.Sync();
        var q = _f.Store.GetAgentTotals(T).Single().Quota;
        Assert.Equal([("five_hour", "5 hours", 90.0), ("weekly", "Weekly", 80.0)], q.Select(x => (x.Window, x.Label, x.UsedPercent!.Value)));
        _f.Thread(B, updated: 60);
        _f.Touch(A, 70);
        await _f.Sync(full: false);
        q = _f.Store.GetAgentTotals(T).Single().Quota;
        Assert.Equal([("five_hour", null), ("weekly", 4.0)], q.Select(x => (x.Window, x.UsedPercent)));
        Assert.Equal((T.AddMinutes(30), T.AddMinutes(600)), (q[1].AsOf, q[1].ResetsAt));
        Assert.NotNull(q[0].Note);
        Assert.Equal(["1 day", "2 hours", "45 minutes"], new[] { "minutes_1440", "minutes_120", "minutes_45" }.Select(CodexQuota.Label));
    }

    // ---------- live sessions ----------

    [Fact]
    public async Task Live_sessions_come_from_the_end_of_the_files()
    {
        string Turn(string type) => Line("event_msg", new { type, turn_id = "t" });
        void Session(string id, int minutesAgo, params string[] lines)
        {
            Append(_f.RolloutPath(id), [Meta(id), .. lines]);
            _f.Thread(id, name: id, updated: 24 * 60 - minutesAgo);
            File.SetLastWriteTimeUtc(_f.RolloutPath(id), _f.Now.AddMinutes(-minutesAgo).UtcDateTime);
        }
        Session(Id(1), 20, Turn("task_started"));
        Session(Id(2), 5, Turn("task_started"), Turn("task_complete"));
        Session(Id(3), 20, Turn("task_started"), Turn("turn_aborted"));
        Session(Id(4), 300, Turn("task_started"));
        Session(Id(5), 1, Turn("task_started"), Turn("task_complete"), Turn("task_started"), Line("response_item", new { type = "message", text = new string('x', 400_000) + "\"payload\":{\"type\":\"task_complete\"" }));
        Assert.Empty(_f.Source.GetLiveSessions());
        await _f.Sync();
        Assert.Equal([(Id(5), true), (Id(2), false), (Id(1), true)], _f.Source.GetLiveSessions().Select(s => (s.SourceId, s.Busy)));
        Assert.Equal(@"D:\src\app", _f.Source.GetLiveSessions()[0].Folder);
    }

    [Fact]
    public async Task The_newest_threads_come_first()
    {
        for (int t = 1; t <= 3; t++) { _f.Thread(Id(t), name: "t" + t, updated: t); _f.Items(Id(t), 1, Agent("x")); }
        var seen = new List<SyncProgress>();
        await _f.Source.SyncAsync(_f.Index, SyncRequest.Everything, new Collect(seen), TestContext.Current.CancellationToken);
        Assert.Contains(new(AgentIds.Codex, "Reading conversations", 3, 3), seen);
        Assert.Equal(["t3", "t2", "t1"], _f.Query("SELECT title FROM conversation ORDER BY id"));
    }

    sealed class Collect(List<SyncProgress> l) : IProgress<SyncProgress> { public void Report(SyncProgress p) { lock (l) l.Add(p); } }
}
