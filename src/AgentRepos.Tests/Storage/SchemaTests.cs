using System.Text;
using AgentRepos.Core;
using AgentRepos.Core.Agents;
using AgentRepos.Core.Model;
using AgentRepos.Core.Storage;
using AgentRepos.Core.Tracking;
using Microsoft.Data.Sqlite;

namespace AgentRepos.Tests.Storage;

public sealed class SchemaTests : IDisposable
{
    const string Secret = "abcdefghij-from-version-1";
    static readonly DateTimeOffset T = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    readonly TestFolder _dir = new();
    readonly string _file;
    public SchemaTests() => _file = _dir["index.db"];
    public void Dispose() => _dir.Dispose();

    void Old(string sql, string schema = Version1)
    {
        using var c = new SqliteConnection("Pooling=False;Data Source=" + _file);
        c.Open();
        using var k = c.CreateCommand();
        k.CommandText = (schema.Length > 0 ? "PRAGMA journal_mode=WAL;" + schema + "PRAGMA user_version=1;" : "") + sql;
        k.ExecuteNonQuery();
    }

    static readonly string Rows = $"""
        INSERT INTO conversation(id,agent,source_id,root_id,title,user_count,last_ms) VALUES(1,'claude','a',1,'{Secret}',1,5);
        WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<3000) INSERT INTO message(conversation_id,key_hash,seq,role,at_ms,text) SELECT 1, i, i, i%3, i, 'the text {Secret} number '||i FROM n;
        INSERT INTO git_action VALUES(1,1,1,'x',NULL,'d:/src/app',1,2,1,0,0,'git branch x {Secret}');
        INSERT INTO file_cursor VALUES('claude','d:/x.jsonl',9,9,'id',0,'',5,'{Secret}');
        INSERT INTO agent_state VALUES('claude','quota','{Secret}');
        INSERT INTO conversation_repo VALUES('r',1,1);
        INSERT INTO merge_verdict VALUES('d:/src/app/.git|main','t','b',1,NULL,NULL,1);
        INSERT INTO snapshot VALUES('r','{Secret}');
        INSERT INTO kv VALUES('journal:D:','5');
        INSERT INTO todo_mark VALUES('r','branch:x','f',1,NULL),('r','branch:y','g',2,77);
        INSERT INTO ref_item VALUES('r','branch:x',1000,1,2000,'tip','d:/wt/x',NULL,3000);
        INSERT INTO activity VALUES(41,'r',1,'branch:x','x','claude',2,4000,'detail');
        """;

    [Fact]
    public void An_index_of_version_1_is_read_again_but_marks_memory_and_activity_stay()
    {
        Old(Rows);
        for (int start = 0; start < 2; start++)
        {
            using var s = new IndexStore(_file);
            var index = s.ForAgent(AgentIds.Claude);
            Assert.Equal((0, 0), (s.CountConversations(new()), s.Search("text", new(), 10).Count));
            Assert.Empty(index.GetCursors("d:/"));
            Assert.Null(index.GetState("quota"));
            Assert.Null(s.GetValue("journal:D:"));
            Assert.Empty(s.LoadSnapshots());
            Assert.Empty(s.GetRefActions());
            Assert.Null(((AgentRepos.Core.Git.IMergeCache)s).Get("d:/src/app/.git|main", "t", "b"));

            var marks = s.GetTodoMarks();
            Assert.Equal((2, "f", TodoState.Done), (marks.Count, marks["r|branch:x"].Fingerprint, marks["r|branch:x"].State));
            Assert.Equal(77, marks["r|branch:y"].SnoozedUntil!.Value.ToUnixTimeMilliseconds());
            var m = Assert.Single(s.GetRefMemory("r")).Value;
            Assert.Equal((1000, 2000, "tip", "d:/wt/x", 3000), (m.CreatedAt!.Value.ToUnixTimeMilliseconds(), m.FirstSeen.ToUnixTimeMilliseconds(), m.LastTip, m.PathKey, m.GoneAt!.Value.ToUnixTimeMilliseconds()));
            Assert.Equal((41, "detail"), (s.GetActivity("r", 10)[^1].Id, s.GetActivity("r", 10)[^1].Detail));
        }
    }

    [Fact]
    public void The_file_has_no_text_of_the_old_version_any_more()
    {
        Old(Rows);
        Assert.True(Contains(_file, Secret));
        using (var s = new IndexStore(_file)) Assert.Equal(["index.db", "index.db-shm", "index.db-wal"], Directory.GetFiles(_dir.Path).Select(Path.GetFileName).Order().Where(f => !Contains(_dir[f!], Secret)));
        Assert.False(Contains(_file, Secret));
        // The app stopped before the file was cleaned: the next start does it
        Old($"CREATE TABLE junk(t); WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<3000) INSERT INTO junk SELECT '{Secret}'||i FROM n; DROP TABLE junk; INSERT INTO kv VALUES('index.compact',''); PRAGMA wal_checkpoint(TRUNCATE);", schema: "");
        Assert.True(Contains(_file, Secret));
        using (var s = new IndexStore(_file)) Assert.Equal(2, s.GetTodoMarks().Count);
        Assert.False(Contains(_file, Secret));
    }

    static bool Contains(string file, string text)
    {
        using var f = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var r = new StreamReader(f, Encoding.Latin1);
        return r.ReadToEnd().Contains(text, StringComparison.Ordinal);
    }

    [Fact]
    public void The_new_index_works_after_the_change()
    {
        Old(Rows);
        using var s = new IndexStore(_file);
        var b = new ImportBatch();
        b.Conversations.Add(new() { SourceId = "a", Title = "Again" });
        b.Messages.Add(new("a", "1", 1, MessageRole.User, "a new widget", T));
        b.Usage.Add(new("u", "a", "m", T, 1, 2, 3, 4));
        s.ForAgent(AgentIds.Claude).Commit(b);
        Assert.Single(s.Search("widget", new(), 10));
        Assert.Equal(new TokenSum(1, 2, 3, 4), s.GetAgentTotals(T).Single().Tokens);
        var e = s.AddActivity([new() { RepoId = "r", Kind = ActivityKind.BranchCreated, ItemKey = "branch:z", Name = "z", At = T }]);
        Assert.Equal(42, e[0].Id);
        s.SetTodoMark("r", "branch:x", null);
        Assert.Single(s.GetTodoMarks());
    }

    [Fact]
    public void A_table_with_another_shape_starts_empty()
    {
        Old(Rows + "ALTER TABLE todo_mark ADD COLUMN extra TEXT;");
        using var s = new IndexStore(_file);
        Assert.Empty(s.GetTodoMarks());
        Assert.Single(s.GetRefMemory("r"));
        s.SetTodoMark("r", "branch:x", new("f", TodoState.Done, null));
        Assert.Single(s.GetTodoMarks());
    }

    [Fact]
    public void An_index_of_a_newer_version_is_not_touched()
    {
        Old("PRAGMA user_version=999;");
        var before = File.ReadAllBytes(_file);
        Assert.Throws<InvalidOperationException>(() => new IndexStore(_file).Dispose());
        Assert.Equal(before, File.ReadAllBytes(_file));
    }

    /// <summary>The tables of the first version, unchanged.</summary>
    const string Version1 = """
        CREATE TABLE conversation(
          id INTEGER PRIMARY KEY, agent TEXT NOT NULL, source_id TEXT NOT NULL, parent_source_id TEXT, root_id INTEGER NOT NULL DEFAULT 0,
          kind INTEGER NOT NULL DEFAULT 0, title TEXT, model TEXT, folder TEXT, branch TEXT, remote_url TEXT, started_ms INTEGER, last_ms INTEGER,
          archived INTEGER NOT NULL DEFAULT 0, source_path TEXT, tokens INTEGER NOT NULL DEFAULT 0, note TEXT,
          user_count INTEGER NOT NULL DEFAULT 0, assistant_count INTEGER NOT NULL DEFAULT 0, UNIQUE(agent, source_id));
        CREATE INDEX ix_conversation_root ON conversation(root_id);
        CREATE INDEX ix_conversation_last ON conversation(kind, last_ms);

        CREATE TABLE message(
          id INTEGER PRIMARY KEY, conversation_id INTEGER NOT NULL, key_hash INTEGER NOT NULL, seq INTEGER NOT NULL, role INTEGER NOT NULL,
          at_ms INTEGER, text TEXT NOT NULL, UNIQUE(conversation_id, key_hash));
        CREATE INDEX ix_message_seq ON message(conversation_id, seq, id);

        CREATE VIRTUAL TABLE message_fts USING fts5(text, content='message', content_rowid='id', tokenize='unicode61 remove_diacritics 2', prefix='2 3');
        CREATE TRIGGER message_ai AFTER INSERT ON message WHEN new.role < 2 BEGIN INSERT INTO message_fts(rowid, text) VALUES(new.id, new.text); END;
        CREATE TRIGGER message_ad AFTER DELETE ON message WHEN old.role < 2 BEGIN INSERT INTO message_fts(message_fts, rowid, text) VALUES('delete', old.id, old.text); END;
        CREATE TRIGGER message_au AFTER UPDATE OF text ON message WHEN old.role < 2 AND old.text IS NOT new.text BEGIN
          INSERT INTO message_fts(message_fts, rowid, text) VALUES('delete', old.id, old.text);
          INSERT INTO message_fts(rowid, text) VALUES(new.id, new.text); END;

        CREATE TABLE usage(
          key_hash INTEGER PRIMARY KEY, conversation_id INTEGER NOT NULL, agent TEXT NOT NULL, model TEXT, at_ms INTEGER,
          input INTEGER NOT NULL, cache_write INTEGER NOT NULL, cache_read INTEGER NOT NULL, output INTEGER NOT NULL, owner_rank INTEGER NOT NULL);
        CREATE INDEX ix_usage_conversation ON usage(conversation_id);

        -- Token sums per hour. The triggers keep them, because a sum over all calls takes half a second and the overview needs it often.
        CREATE TABLE usage_hour(agent TEXT NOT NULL, hour INTEGER NOT NULL, input INTEGER NOT NULL, cache_write INTEGER NOT NULL, cache_read INTEGER NOT NULL, output INTEGER NOT NULL,
          PRIMARY KEY(agent, hour)) WITHOUT ROWID;
        CREATE TRIGGER usage_ai AFTER INSERT ON usage BEGIN
          INSERT INTO usage_hour VALUES(new.agent, coalesce(new.at_ms,0)/3600000, new.input, new.cache_write, new.cache_read, new.output)
          ON CONFLICT(agent, hour) DO UPDATE SET input=input+excluded.input, cache_write=cache_write+excluded.cache_write, cache_read=cache_read+excluded.cache_read, output=output+excluded.output; END;
        CREATE TRIGGER usage_ad AFTER DELETE ON usage BEGIN
          UPDATE usage_hour SET input=input-old.input, cache_write=cache_write-old.cache_write, cache_read=cache_read-old.cache_read, output=output-old.output
          WHERE agent=old.agent AND hour=coalesce(old.at_ms,0)/3600000; END;
        CREATE TRIGGER usage_au AFTER UPDATE ON usage
          WHEN (old.at_ms, old.input, old.cache_write, old.cache_read, old.output) IS NOT (new.at_ms, new.input, new.cache_write, new.cache_read, new.output) BEGIN
          UPDATE usage_hour SET input=input-old.input, cache_write=cache_write-old.cache_write, cache_read=cache_read-old.cache_read, output=output-old.output
          WHERE agent=old.agent AND hour=coalesce(old.at_ms,0)/3600000;
          INSERT INTO usage_hour VALUES(new.agent, coalesce(new.at_ms,0)/3600000, new.input, new.cache_write, new.cache_read, new.output)
          ON CONFLICT(agent, hour) DO UPDATE SET input=input+excluded.input, cache_write=cache_write+excluded.cache_write, cache_read=cache_read+excluded.cache_read, output=output+excluded.output; END;

        CREATE TABLE path_use(
          conversation_id INTEGER NOT NULL, use INTEGER NOT NULL, path_key TEXT NOT NULL, first_ms INTEGER, last_ms INTEGER, count INTEGER NOT NULL,
          PRIMARY KEY(conversation_id, use, path_key)) WITHOUT ROWID;
        CREATE INDEX ix_path_use ON path_use(path_key, use);

        CREATE TABLE git_action(
          conversation_id INTEGER NOT NULL, key_hash INTEGER NOT NULL, verb INTEGER NOT NULL, branch TEXT, path_key TEXT, folder_key TEXT,
          started_ms INTEGER, ended_ms INTEGER, succeeded INTEGER, is_dynamic INTEGER NOT NULL, confirmed INTEGER NOT NULL, command TEXT NOT NULL,
          PRIMARY KEY(conversation_id, key_hash)) WITHOUT ROWID;
        CREATE INDEX ix_git_action ON git_action(verb, started_ms);

        CREATE TABLE commit_claim(conversation_id INTEGER NOT NULL, sha TEXT NOT NULL, branch TEXT, folder_key TEXT, at_ms INTEGER,
          PRIMARY KEY(sha, conversation_id)) WITHOUT ROWID;

        CREATE TABLE agent_worktree(agent TEXT NOT NULL, path_key TEXT NOT NULL, created_ms INTEGER NOT NULL, branch TEXT, source_branch TEXT,
          repo_key TEXT, source_id TEXT, registry TEXT NOT NULL, risk_ms INTEGER, PRIMARY KEY(agent, path_key, created_ms)) WITHOUT ROWID;
        CREATE TABLE branch_link(conversation_id INTEGER NOT NULL, branch TEXT NOT NULL, repo_key TEXT NOT NULL DEFAULT '', relation INTEGER NOT NULL, at_ms INTEGER,
          PRIMARY KEY(conversation_id, branch, repo_key, relation)) WITHOUT ROWID;
        CREATE TABLE pull_request(conversation_id INTEGER NOT NULL, url TEXT NOT NULL, number INTEGER NOT NULL, repository TEXT, branch TEXT, state TEXT, at_ms INTEGER,
          PRIMARY KEY(url, conversation_id)) WITHOUT ROWID;

        CREATE TABLE quota(agent TEXT NOT NULL, window TEXT NOT NULL, label TEXT NOT NULL, used REAL, resets_ms INTEGER, estimated INTEGER NOT NULL,
          reached INTEGER NOT NULL, as_of_ms INTEGER NOT NULL, note TEXT, PRIMARY KEY(agent, window)) WITHOUT ROWID;
        CREATE TABLE file_cursor(agent TEXT NOT NULL, path TEXT NOT NULL, size INTEGER NOT NULL, offset INTEGER NOT NULL, file_id TEXT NOT NULL,
          head_length INTEGER NOT NULL, head_hash TEXT NOT NULL, write_ticks INTEGER NOT NULL, state TEXT, PRIMARY KEY(agent, path)) WITHOUT ROWID;
        CREATE TABLE agent_state(agent TEXT NOT NULL, key TEXT NOT NULL, value TEXT NOT NULL, PRIMARY KEY(agent, key)) WITHOUT ROWID;

        CREATE TABLE conversation_repo(repo_id TEXT NOT NULL, conversation_id INTEGER NOT NULL, weight INTEGER NOT NULL,
          PRIMARY KEY(repo_id, conversation_id)) WITHOUT ROWID;
        CREATE INDEX ix_conversation_repo ON conversation_repo(conversation_id);

        CREATE TABLE ref_item(repo_id TEXT NOT NULL, item_key TEXT NOT NULL, created_ms INTEGER, created_source INTEGER NOT NULL, first_seen_ms INTEGER NOT NULL,
          last_tip TEXT, path_key TEXT, former TEXT, gone_ms INTEGER, PRIMARY KEY(repo_id, item_key)) WITHOUT ROWID;
        CREATE TABLE activity(id INTEGER PRIMARY KEY, repo_id TEXT NOT NULL, kind INTEGER NOT NULL, item_key TEXT NOT NULL, name TEXT NOT NULL,
          agent TEXT, agent_level INTEGER NOT NULL, at_ms INTEGER NOT NULL, detail TEXT);
        CREATE INDEX ix_activity ON activity(at_ms);
        CREATE TABLE todo_mark(repo_id TEXT NOT NULL, item_key TEXT NOT NULL, fingerprint TEXT NOT NULL, state INTEGER NOT NULL, until_ms INTEGER,
          PRIMARY KEY(repo_id, item_key)) WITHOUT ROWID;
        CREATE TABLE merge_verdict(repo_key TEXT NOT NULL, tip TEXT NOT NULL, base TEXT NOT NULL, state INTEGER NOT NULL, merged_commit TEXT, conflicts INTEGER,
          at_ms INTEGER NOT NULL, PRIMARY KEY(repo_key, tip, base)) WITHOUT ROWID;
        CREATE TABLE snapshot(repo_id TEXT PRIMARY KEY, json TEXT NOT NULL) WITHOUT ROWID;
        CREATE TABLE kv(key TEXT PRIMARY KEY, value TEXT NOT NULL) WITHOUT ROWID;

        """;
}
