using System.Text;
using AgentRepos.Core.Agents;
using AgentRepos.Core.Agents.Claude;
using AgentRepos.Core.Model;
using AgentRepos.Core.Tracking;
using Microsoft.Data.Sqlite;
using static AgentRepos.Tests.Agents.Claude.ClaudeFixture;

namespace AgentRepos.Tests.Agents.Claude;

public sealed class ClaudeSourceTests : IDisposable
{
    const string RepoKey = "d:/src/app";
    readonly ClaudeFixture _f = new();
    public void Dispose() => _f.Dispose();

    static string[] Talk() =>
    [
        Text(new { type = "custom-title", customTitle = "Add a frobnicator", sessionId = S1 }),
        Prompt(0, "please add a frobnicator"),
        Answer(2, "I will look at the code"),
        Call(3, "t1", "Edit", new { file_path = @"D:\Src\App\src\a.cs", old_string = "secret old text", new_string = "new text" }),
        Result(4, "t1"),
        Call(5, "t2", "Bash", new { command = "git checkout -b feat/x && git commit -m \"add it\"", description = "Commit" }),
        Result(7, "t2", "Switched to a new branch 'feat/x'\n[feat/x 1a2b3c4] add it\n 1 file changed"),
        Answer(9, "The frobnicator works", "msg_2", 40),
    ];

    [Fact]
    public async Task First_sync_reads_the_conversation()
    {
        var path = _f.Main(S1, Talk());
        await _f.Sync();

        var c = _f.Conversation(S1);
        Assert.Equal(("Add a frobnicator", "claude-test", Repo, "main", path), (c.Title, c.Model, c.Folder, c.Branch, c.SourcePath));
        Assert.Equal((T, T.AddSeconds(9)), (c.StartedAt, c.LastActiveAt));
        Assert.Equal(TokenCoverage.Recorded, c.Coverage);
        // msg_1, msg_c (two lines with the same id) and msg_2
        Assert.Equal((9, 60, 300, 55), (c.Tokens.Input, c.Tokens.CacheWrite, c.Tokens.CacheRead, c.Tokens.Output));
        Assert.Equal([(MessageRole.User, "please add a frobnicator"), (MessageRole.Assistant, "I will look at the code"), (MessageRole.Assistant, "The frobnicator works")],
            _f.Messages(S1).Select(m => (m.Role, m.Text)));
        Assert.Equal([@"Edit: D:\Src\App\src\a.cs", "Bash: git checkout -b feat/x && git commit -m \"add it\""], _f.Messages(S1, true).Where(m => m.Role == MessageRole.Tool).Select(m => m.Text));
        Assert.Empty(_f.Store.Search("secret", new(), 10));
        Assert.Equal((1, 7), (_f.Edits(RepoKey), _f.Uses(RepoKey)));

        var create = Assert.Single(_f.Store.GetRefActions());
        Assert.Equal((GitVerb.BranchCreate, "feat/x", RepoKey, T.AddSeconds(5), T.AddSeconds(7), true, true),
            (create.Verb, create.Branch, create.FolderKey, create.StartedAt!.Value, create.EndedAt!.Value, create.Succeeded!.Value, create.Confirmed));
        Assert.Equal("feat/x", Assert.Single(_f.Store.GetCommitClaims(["1a2b3c4" + new string('0', 33)])).Branch);
        Assert.Contains(_f.Store.GetBranchLinks(), l => l is { Branch: "main", Relation: BranchRelation.StartedOn, RepoPathKey: RepoKey });
    }

    [Fact]
    public async Task Sync_without_changes_writes_nothing()
    {
        _f.Main(S1, Talk());
        _f.AppSession("a", new { sessionId = "local_a", cliSessionId = S1, title = "From the app", cwd = Repo, originCwd = Repo, createdAt = Ms(T), lastActivityAt = Ms(T) });
        _f.App("plan-usage-history.json", new { version = 2, samples = new[] { new { t = Ms(T), org = "o", u = new { sd = 12 } } } });
        await _f.Sync();
        long version = _f.Store.Version;
        await _f.Sync();
        await _f.Sync(new(false, [_f.Dir[$"home/.claude/projects/{Slug}"]], []));
        Assert.Equal(version, _f.Store.Version);
        Assert.Equal((1, 7), (_f.Edits(RepoKey), _f.Uses(RepoKey)));
    }

    [Fact]
    public async Task Appended_lines_are_added_once_and_a_result_finds_its_call()
    {
        var path = _f.Main(S1, [.. Talk(), Call(20, "t3", "Bash", new { command = "git worktree add -b feat/y ../wt" }), Call(21, "t4", "Write", new { file_path = "src/b.cs", content = "x" })]);
        await _f.Sync();
        var open = Assert.Single(_f.Store.GetRefActions(), a => a.Verb == GitVerb.WorktreeAdd);
        Assert.Equal((null, false, "d:/src/wt"), (open.EndedAt, open.Confirmed, open.PathKey));
        Assert.Equal(1, _f.Edits(RepoKey));

        Append(path, Result(25, "t3", "Preparing worktree (new branch 'feat/y')"), Result(26, "t4"), Prompt(30, "thanks"));
        await _f.SyncFile(path);
        var done = Assert.Single(_f.Store.GetRefActions(), a => a.Verb == GitVerb.WorktreeAdd);
        Assert.Equal((T.AddSeconds(20), T.AddSeconds(25), true, true), (done.StartedAt!.Value, done.EndedAt!.Value, done.Confirmed, done.Succeeded!.Value));
        // The relative path is below the folder of the call.
        Assert.Equal((2, 12), (_f.Edits(RepoKey), _f.Uses(RepoKey)));
        Assert.Equal(4, _f.Messages(S1).Count);
        Assert.Equal(1, _f.Source.LastSync.Files);
        Assert.Equal(3, _f.Source.LastSync.Lines);
    }

    [Fact]
    public async Task A_line_without_its_end_waits_for_the_rest()
    {
        var path = _f.Main(S1, Prompt(0, "first"));
        var line = Prompt(1, "second");
        File.AppendAllText(path, line[..50]);
        await _f.Sync();
        Assert.Single(_f.Messages(S1));
        File.AppendAllText(path, line[50..] + "\n");
        await _f.Sync();
        Assert.Equal(["first", "second"], _f.Messages(S1).Select(m => m.Text));
    }

    [Fact]
    public async Task A_rewritten_file_replaces_the_old_records()
    {
        var path = _f.Main(S1, Talk());
        await _f.Sync();
        File.WriteAllText(path, string.Concat(Talk().Skip(1).Append(Prompt(50, "one more prompt after the rewrite")).Select(l => l + "\n")));
        await _f.Sync();
        Assert.Equal((1, 8), (_f.Edits(RepoKey), _f.Uses(RepoKey)));
        Assert.Equal(4, _f.Messages(S1).Count);
        Assert.Single(_f.Store.GetRefActions());
        Assert.Equal(55, _f.Conversation(S1).Tokens.Output);
    }

    [Fact]
    public async Task Damaged_and_unknown_lines_are_skipped()
    {
        _f.Main(S1, Prompt(0, "before"), new string('\0', 5000), "{\"type\":\"user\",\"message\":{\"content\":\"cut", "not json", "[1,2]", "{}", "{\"type\":5,\"message\":7,\"cwd\":{},\"timestamp\":\"soon\"}",
            "{\"type\":\"assistant\",\"message\":{\"id\":\"m\",\"model\":\"claude-test\",\"usage\":\"none\",\"content\":\"text\"},\"timestamp\":1}",
            "{\"type\":\"user\",\"message\":{\"content\":[1,null,{\"type\":\"text\",\"text\":5},{\"type\":\"tool_result\"}]},\"toolUseResult\":[],\"origin\":\"x\"}",
            "{\"type\":\"never-seen-before\",\"message\":{\"content\":\"hidden\"}}", "{\"type\":\"worktree-state\",\"worktreeSession\":null}", Prompt(1, "after"));
        await _f.Sync();
        Assert.Equal(["before", "after"], _f.Messages(S1).Where(m => m.Role == MessageRole.User).Select(m => m.Text));
        Assert.Equal(12, _f.Source.LastSync.Lines);
        Assert.Equal(4, _f.Source.LastSync.BadLines);
    }

    [Fact]
    public async Task Only_text_of_a_person_is_a_user_message()
    {
        _f.Main(S1,
            Prompt(0, "<system-reminder>\ninjected one\n</system-reminder>\nreal question"),
            User(1, new object[] { new { type = "text", text = "<system-reminder>injected two</system-reminder>" }, new { type = "text", text = "second question" }, new { type = "image", source = new { data = "AAAA" } } }, "human"),
            User(2, "internal note", meta: true),
            User(3, "<task-notification>done</task-notification>", "task-notification"),
            User(4, "message of a peer", "peer", meta: true),
            User(5, "long summary of the past", summary: true),
            User(6, "<command-name>/fix</command-name>\n<command-message>fix</command-message>\n<command-args>the login page</command-args>"),
            User(7, "<command-name>/compact</command-name>\n<command-message>compact</command-message>\n<command-args></command-args>"),
            User(8, "<local-command-stdout>printed</local-command-stdout>"),
            User(9, new object[] { new { type = "text", text = "[Request interrupted by user for tool use]" } }),
            User(10, "<ci-monitor-event>build failed</ci-monitor-event>", "human"),
            User(11, "What does <system-reminder> mean in the logs?", "human"),
            User(12, "typed in an older version"));
        await _f.Sync();
        var m = _f.Messages(S1);
        Assert.Equal(["real question", "second question\n[image]", "/fix the login page", "What does <system-reminder> mean in the logs?", "typed in an older version"], m.Where(x => x.Role == MessageRole.User).Select(x => x.Text));
        Assert.Equal(["Earlier messages were summarized to save space", "/compact", "Interrupted by the user"], m.Where(x => x.Role == MessageRole.Notice).Select(x => x.Text));
        Assert.Equal("real question", _f.Conversation(S1).Title);
    }

    [Fact]
    public async Task Secrets_and_addresses_do_not_get_into_the_index()
    {
        const string Mail = "someone@example.com", Key = "sk-test-abcdefghijklmnop";
        var path = _f.Main(S1, Prompt(0, $"Write to {Mail}"), Answer(1, $"Sent to {Mail} with {Key}"), Prompt(2, "-----BEGIN PRIVATE KEY-----\nabcdef\n-----END PRIVATE KEY-----\nis the key"),
            Call(3, "b", "Bash", new { command = $"git -c user.email={Mail} commit -m x" }), Result(4, "b"));
        _f.Agent(S1, "aaaa", User(1, $"Ask {Mail}"), Answer(2, "ok"));
        await _f.Sync();
        var facts = Facts(_f.Store);
        Assert.DoesNotContain(facts, x => x.Contains(Mail) || x.Contains(Key) || x.Contains("abcdef"));
        Assert.Contains(_f.Messages(S1), m => m.Text == "Write to ***");
        Assert.Equal("Write to ***", _f.Conversation(S1).Title);

        Append(path, Text(new { type = "custom-title", customTitle = $"Mail for {Mail}", sessionId = S1 }));
        await _f.Sync();
        Assert.Equal("Mail for ***", _f.Conversation(S1).Title);
        _f.AppSession("a", new { sessionId = "local_a", cliSessionId = S1, title = $"App {Mail}", cwd = Repo, originCwd = Repo, createdAt = Ms(T), lastActivityAt = Ms(T) });
        await _f.Sync();
        Assert.Equal("App ***", _f.Conversation(S1).Title);
    }

    [Fact]
    public async Task Answers_in_a_question_dialog_are_user_messages()
    {
        _f.Main(S1, Prompt(0, "start"), Call(1, "q", "AskUserQuestion", new { questions = new[] { new { question = "Which color?" } } }),
            Result(9, "q", "User answered", details: new { questions = Array.Empty<object>(), answers = new Dictionary<string, object> { ["Which color?"] = "dark green", ["Which sizes?"] = new[] { "S", "M" } } }));
        await _f.Sync();
        Assert.Equal("Which color? dark green\nWhich sizes? S, M", _f.Messages(S1)[^1].Text);
    }

    [Fact]
    public async Task Tokens_count_once_per_message_and_belong_to_the_original()
    {
        // Copied lines keep their uuid, so it is unique in one conversation only.
        var copied = Answer(1, "part one", "shared", 5);
        var original = _f.Main(S1, Prompt(0, "a"), copied, Answer(2, "part two", "shared", 30), Answer(3, "limit", "syn", 9, model: "<synthetic>"),
            Answer(4, "with advice", "adv", 7, usage: new
            {
                input_tokens = 3, cache_creation_input_tokens = 20, cache_read_input_tokens = 100, output_tokens = 7,
                iterations = new object[] { new { type = "message", input_tokens = 3, output_tokens = 7 }, new { type = "advisor_message", model = "claude-advisor", input_tokens = 50, output_tokens = 11 } }
            }));
        // A fork copies the history. It is written with the session id of the original, and its file can look older.
        var fork = _f.Main(S2, Prompt(0, "a"), copied, Answer(9, "own", "own", 1, session: S2));
        File.SetCreationTimeUtc(fork, File.GetCreationTimeUtc(original).AddDays(-1));
        await _f.Sync();
        Assert.Equal(30 + 7 + 11, _f.Conversation(S1).Tokens.Output);
        Assert.Equal(3 + 3 + 50, _f.Conversation(S1).Tokens.Input);
        Assert.Equal(1, _f.Conversation(S2).Tokens.Output);
        Assert.Contains(_f.Messages(S1), m => m.Text == "part one");
        Assert.Contains(_f.Messages(S2), m => m.Text == "part one");
    }

    [Fact]
    public async Task Subagent_belongs_to_its_parent_and_owns_its_worktree()
    {
        const string wt = Repo + @"\.claude\worktrees\agent-0123456789abcdef";
        _f.Main(S1, Prompt(0, "start two agents"));
        _f.Agent(S1, "0123456789abcdef01", User(1, "Read the parser and report", cwd: wt + @"\src"), Answer(2, "agent text about parsers", "a1", 8, cwd: wt), Call(3, "e", "Edit", new { file_path = wt + @"\x.cs" }, cwd: wt), Result(4, "e", cwd: wt));
        _f.Dir.Write($"home/.claude/projects/{Slug}/{S1}/subagents/agent-0123456789abcdef01.meta.json", Text(new { agentType = "Explore", description = "Read the parser", toolUseId = "t" }));
        _f.Agent(S1, "ffff", User(5, "Second level\nmore"), Answer(6, "deep", "a2", 4));
        _f.Dir.Write($"home/.claude/projects/{Slug}/{S1}/subagents/agent-ffff.meta.json", Text(new { parentAgentId = "0123456789abcdef01", spawnDepth = 2 }));
        _f.Dir.Write($"home/.claude/projects/{Slug}/{S1}/subagents/workflows/wf_1a2b/agent-eeee.jsonl", User(7, "Task of a workflow", cwd: Repo + @"\.claude\worktrees\wf_1a2b-3") + "\n" + Answer(8, "flow", "a3", 2) + "\n");
        _f.Dir.Write($"home/.claude/projects/{Slug}/{S1}/subagents/workflows/wf_1a2b/journal.jsonl", "{\"type\":\"started\"}\n");
        await _f.Sync();

        var c = _f.Conversation(S1);
        Assert.Equal((3, 1, 0), (c.Subagents, c.UserMessages, c.AssistantMessages));
        Assert.Equal(8 + 5 + 4 + 2, c.Tokens.Output);
        var subs = _f.Store.GetSubagents(c.Id);
        Assert.Equal(["Read the parser", "Second level", "Task of a workflow"], subs.Select(s => s.Title));
        // The task comes from Claude, not from a person.
        Assert.Equal([MessageRole.Notice, MessageRole.Assistant], _f.Store.GetMessages(subs[0].Id, false, 0, 10).Select(m => m.Role));
        Assert.Empty(_f.Store.Search("report", new(), 10));
        Assert.Equal(c.Id, Assert.Single(_f.Store.GetEdits("d:/src/app/.claude/worktrees/agent-0123456789abcdef", [])).ConversationId);

        var trees = _f.Store.GetAgentWorktrees().OrderBy(w => w.PathKey).ToList();
        Assert.Equal([("d:/src/app/.claude/worktrees/agent-0123456789abcdef", "worktree-agent-0123456789abcdef"), ("d:/src/app/.claude/worktrees/wf_1a2b-3", "worktree-wf_1a2b-3")], trees.Select(w => (w.PathKey, w.Branch)));
        Assert.All(trees, w => Assert.Equal((RepoKey, (long?)c.Id), (w.RepoPathKey, w.ConversationId)));
    }

    [Fact]
    public async Task A_moved_file_continues_and_an_old_copy_is_ignored()
    {
        var path = _f.Main(S1, Talk());
        await _f.Sync();
        // Claude moves the transcript when the session goes to a worktree, and later back.
        var moved = _f.Dir[$"home/.claude/projects/D--Src-App-wt/{S1}.jsonl"];
        Directory.CreateDirectory(Path.GetDirectoryName(moved)!);
        File.Move(path, moved);
        Append(moved, Text(new { type = "relocated", relocatedCwd = @"D:\Src\App-wt", sessionId = S1 }), Prompt(40, "in the worktree", @"D:\Src\App-wt"));
        await _f.SyncFile(moved);
        Assert.Equal(2, _f.Source.LastSync.Lines);
        Assert.Equal((moved, @"D:\Src\App-wt", 4), (_f.Conversation(S1).SourcePath, _f.Conversation(S1).Folder, _f.Messages(S1).Count));
        File.Move(moved, path);
        Append(path, Prompt(50, "back again"));
        await _f.Sync();
        Assert.Equal(1, _f.Source.LastSync.Lines);
        Assert.Equal((1, 8, 5), (_f.Edits(RepoKey), _f.Uses(RepoKey), _f.Messages(S1).Count));

        // An older partial copy in another folder.
        File.WriteAllText(moved, Talk()[1] + "\n");
        File.SetLastWriteTimeUtc(moved, File.GetLastWriteTimeUtc(path).AddHours(-1));
        long version = _f.Store.Version;
        await _f.Sync();
        await _f.SyncFile(moved);
        Assert.Equal((version, 5), (_f.Store.Version, _f.Messages(S1).Count));
    }

    [Fact]
    public async Task Calls_in_a_script_use_the_times_of_the_host_records()
    {
        // The lines of the inner calls follow after the script, all with the time of that moment.
        _f.Main(S1, Prompt(0, "go"),
            Call(10, "r1", "REPL", new { code = "await $`git worktree add -b from-code ../no`", description = "Make the worktree" }),
            HostRow(12, new { type = "tool_use", id = "i1", name = "Bash", input = new { command = "git worktree add -b feat/a ../a" } }, "r1"),
            HostRow(15, new { type = "tool_result", tool_use_id = "i1", content = "x" }, "r1"),
            Result(60, "r1", "script output"),
            Call(300, "i1", "Bash", new { command = "git worktree add -b feat/a ../a" }, isVirtual: true, ranBy: "r1", message: "v"), Result(300, "i1", isVirtual: true),
            Call(300, "i2", "Write", new { file_path = Repo + @"\w.cs", content = "x" }, isVirtual: true, ranBy: "r1", message: "v"), Result(300, "i2", isVirtual: true),
            Call(400, "r2", "REPL", new { code = "x" }), Result(420, "r2"),
            Call(500, "i3", "Bash", new { command = "git checkout -b feat/b" }, isVirtual: true, ranBy: "r2", message: "v"), Result(500, "i3", isVirtual: true));
        await _f.Sync();
        Assert.Equal([("feat/a", T.AddSeconds(12), T.AddSeconds(15)), ("feat/b", T.AddSeconds(400), T.AddSeconds(420))],
            _f.Store.GetRefActions().OrderBy(a => a.StartedAt).Select(a => (a.Branch!, a.StartedAt!.Value, a.EndedAt!.Value)));
        Assert.Equal(1, _f.Edits(RepoKey));
        Assert.Equal(["REPL: Make the worktree", "Bash: git worktree add -b feat/a ../a"], _f.Messages(S1, true).Where(m => m.Role == MessageRole.Tool).Take(2).Select(m => m.Text));
        Assert.Equal(5, _f.Conversation(S1).Tokens.Output);
    }

    [Fact]
    public async Task Very_long_lines_and_times_that_go_back()
    {
        _f.Main(S1, Prompt(50, "start"), Call(51, "b", "Bash", new { command = "bash make.sh && git commit -F message.txt" }), Result(55, "b", new string('x', 3_000_000) + "\n[topic 9f8e7d6] from the script\n"),
            Call(56, "g", "Grep", new { pattern = "x" }), Result(57, "g", "[topic 1111111] text of a file, not of git"), Answer(20, "end"));
        await _f.Sync();
        Assert.Equal((T.AddSeconds(50), T.AddSeconds(57)), (_f.Conversation(S1).StartedAt, _f.Conversation(S1).LastActiveAt));
        Assert.Equal(["start", "end"], _f.Messages(S1).Select(m => m.Text));
        Assert.Single(_f.Store.GetCommitClaims(["9f8e7d6" + new string('0', 33), "1111111" + new string('0', 33)]));
    }

    [Fact]
    public async Task Recorded_branch_is_used_for_the_first_folder_only()
    {
        // The recorded branch does not follow the folder of the line.
        _f.Main(S1, Prompt(0, "a"), Prompt(1, "b", @"D:\Src\Other", "other"), Prompt(2, "c", Repo, "HEAD"), Prompt(3, "d", Repo, "feat/x"), Prompt(4, "e", Repo, "feat/x"));
        await _f.Sync();
        Assert.Equal([("feat/x", BranchRelation.Interacted), ("main", BranchRelation.StartedOn)], _f.Store.GetBranchLinks().OrderBy(l => l.Branch).Select(l => (l.Branch, l.Relation)));
        Assert.Equal(1, _f.Uses("d:/src/other"));
    }

    [Fact]
    public async Task Changed_folders_are_searched_for_transcripts()
    {
        _f.Main(S1, Prompt(0, "main"));
        _f.Agent(S1, "aaaa", User(1, "task"), Answer(2, "agent"));
        await _f.Sync(new(false, [_f.Dir[$"home/.claude/projects/{Slug}/{S1}/tool-results"], _f.Dir["elsewhere"]], [_f.Dir["home/.claude/settings.json"]]));
        Assert.Equal(0, _f.Source.LastSync.Files);
        await _f.Sync(new(false, [_f.Dir[$"home/.claude/projects/{Slug}/{S1}/subagents"]], []));
        Assert.Equal(1, _f.Source.LastSync.Files);
        await _f.Sync(new(false, [_f.Dir[$"home/.claude/projects/{Slug}"]], []));
        Assert.Equal((1, 1), (_f.Source.LastSync.Files, _f.Conversation(S1).Subagents));
    }

    /// <summary>One session writes a line every few seconds, and the journal names only the folder.</summary>
    [Fact]
    public async Task A_new_line_does_not_load_the_records_of_other_transcripts()
    {
        var path = _f.Main(S1, Prompt(0, "one"));
        for (int i = 0; i < 60; i++) _f.Main($"{i:x8}-1111-4111-8111-111111111111", Prompt(i, "other " + i));
        _f.AppSession("a", new { sessionId = "local_a", cliSessionId = S1, title = "Title of the app", cwd = Repo, originCwd = Repo, createdAt = Ms(T), lastActivityAt = Ms(T) });
        var index = new Counter(_f.Index);
        Task Sync(SyncRequest r) { index.Read.Clear(); return _f.Source.SyncAsync(index, r, null, TestContext.Current.CancellationToken); }
        SyncRequest folder = new(false, [_f.Dir[$"home/.claude/projects/{Slug}"]], []);
        await Sync(SyncRequest.Everything);
        Append(path, Prompt(5, "two"));
        await Sync(folder);
        Assert.Equal((1, 1), (_f.Source.LastSync.Files, _f.Source.LastSync.Lines));
        Assert.Equal([path], index.Read);
        await Sync(folder);
        Assert.Equal((0, 0), (_f.Source.LastSync.Files, index.Read.Count));
        // A new transcript has no record. That is not a reason to look for it everywhere.
        _f.Main(S2, Prompt(6, "new"));
        await Sync(folder);
        Assert.Equal((1, 0), (_f.Source.LastSync.Files, index.Read.Count));
        // Moved to the folder of a worktree
        var moved = _f.Dir[$"home/.claude/projects/D--Src-App-wt/{S1}.jsonl"];
        Directory.CreateDirectory(Path.GetDirectoryName(moved)!);
        File.Move(path, moved);
        Append(moved, Prompt(7, "three"));
        await Sync(new(false, [Path.GetDirectoryName(moved)!], []));
        Assert.Equal([path], index.Read);
        Append(moved, Prompt(8, "four"));
        await Sync(new(false, [Path.GetDirectoryName(moved)!], []));
        Assert.Equal([moved], index.Read);
        Assert.Equal(("Title of the app", 4, moved), (_f.Conversation(S1).Title, _f.Conversation(S1).UserMessages, _f.Conversation(S1).SourcePath));
        // The app writes its store: the title is read again.
        _f.AppSession("a", new { sessionId = "local_a", cliSessionId = S1, title = "Renamed", cwd = Repo, originCwd = Repo, createdAt = Ms(T), lastActivityAt = Ms(T) });
        Append(moved, Prompt(9, "five"));
        await Sync(new(false, [_f.Dir["roaming/Claude/claude-code-sessions/a/o"], Path.GetDirectoryName(moved)!], []));
        Assert.Equal(("Renamed", 5), (_f.Conversation(S1).Title, _f.Conversation(S1).UserMessages));
        Append(moved, Prompt(10, "six"));
        await Sync(new(false, [Path.GetDirectoryName(moved)!], []));
        Assert.Equal(("Renamed", 6), (_f.Conversation(S1).Title, _f.Conversation(S1).UserMessages));
    }

    [Fact]
    public async Task A_failed_write_is_done_again_by_the_next_sync()
    {
        var path = _f.Main(S1, Prompt(0, "one"));
        bool fail = false;
        var index = new Counter(_f.Index) { BeforeCommit = b => { if (fail && b.Count > 0) throw new IOException("full"); } };
        Task Sync(string folder) => _f.Source.SyncAsync(index, new(false, [_f.Dir[folder]], []), null, TestContext.Current.CancellationToken);
        const string Transcripts = $"home/.claude/projects/{Slug}", Store = "roaming/Claude/claude-code-sessions";
        await Sync(Transcripts);
        Append(path, Prompt(5, "two"));
        _f.AppSession("a", new { sessionId = "local_a", cliSessionId = S1, title = "Title of the app", cwd = Repo, originCwd = Repo, createdAt = Ms(T), lastActivityAt = Ms(T) });
        fail = true;
        await Assert.ThrowsAsync<IOException>(() => Sync(Transcripts));
        await Assert.ThrowsAsync<IOException>(() => Sync(Store));
        fail = false;
        await Sync(Transcripts);
        Assert.Equal(("Title of the app", 2), (_f.Conversation(S1).Title, _f.Conversation(S1).UserMessages));
    }

    sealed class Counter(IAgentIndex inner) : IAgentIndex
    {
        public List<string> Read { get; } = [];
        public Action<ImportBatch>? BeforeCommit { get; init; }
        public FileCursor? GetCursor(string path) { lock (Read) Read.Add(path); return inner.GetCursor(path); }
        public IReadOnlyDictionary<string, FileCursor> GetCursors(string prefix) { lock (Read) Read.Add(prefix + "*"); return inner.GetCursors(prefix); }
        public string? GetState(string key) => inner.GetState(key);
        public void Commit(ImportBatch batch) { BeforeCommit?.Invoke(batch); inner.Commit(batch); }
    }

    [Fact]
    public async Task Failed_edits_do_not_count_and_a_background_call_has_no_end()
    {
        _f.Main(S1, Call(1, "e1", "Edit", new { file_path = Repo + @"\a.cs" }), Result(2, "e1", "String not found", error: true),
            Call(3, "b1", "Bash", new { command = "git push -u origin feat/x", run_in_background = true }), Result(4, "b1", "Command running in background"),
            Call(5, "b2", "Bash", new { command = "git checkout -b taken" }), Result(6, "b2", "fatal: a branch named 'taken' already exists", error: true));
        await _f.Sync();
        Assert.Equal(0, _f.Edits(RepoKey));
        var push = Assert.Single(_f.Store.GetCommitActions(T, T.AddMinutes(1)));
        Assert.Equal((null, null), (push.EndedAt, push.Succeeded));
        Assert.False(Assert.Single(_f.Store.GetRefActions()).Succeeded);
    }

    [Fact]
    public async Task Git_summary_of_claude_code_adds_quiet_commits_pushes_and_pull_requests()
    {
        _f.Main(S1,
            Call(1, "c1", "Bash", new { command = "git -C ../other commit -qm x" }), Result(2, "c1", "", details: new { stdout = "", gitOperation = new { commit = new { sha = "abcdef1", kind = "committed", branch = "feat/q" } } }),
            Call(3, "c2", "Bash", new { command = "git push" }), Result(4, "c2", "", details: new { gitOperation = new { push = new { branch = "feat/q" } } }),
            Call(5, "c3", "Bash", new { command = "gh pr create --fill" }), Result(6, "c3", "", details: new { gitOperation = new { pr = new { number = 7, action = "created", url = "https://github.com/me/app/pull/7" } } }),
            Text(new { type = "pr-link", prNumber = 7, prUrl = "https://github.com/me/app/pull/7", prRepository = "me/app", timestamp = "2026-12-01T12:00:08.000Z", sessionId = S1 }));
        await _f.Sync();
        var claim = Assert.Single(_f.Store.GetCommitClaims(["abcdef1" + new string('0', 33)]));
        Assert.Equal("feat/q", claim.Branch);
        Assert.Equal("feat/q", Assert.Single(_f.Store.GetCommitActions(T, T.AddMinutes(1)), a => a.Verb == GitVerb.Push).Branch);
        Assert.Contains(_f.Store.GetBranchLinks(), l => l is { Branch: "feat/q", Relation: BranchRelation.Wrote });
        var pr = Assert.Single(_f.Store.GetPullRequests());
        Assert.Equal((7, "me/app"), (pr.Number, pr.Repository));
    }

    [Theory]
    [InlineData(1)] [InlineData(2)] [InlineData(3)]
    public async Task Reading_in_pieces_gives_the_same_index_as_reading_at_once(int seed)
    {
        string[] lines =
        [
            .. Talk(),
            Call(20, "r1", "REPL", new { code = "x", description = "Two worktrees" }),
            HostRow(21, new { type = "tool_use", id = "i1", name = "Bash", input = new { } }, "r1"), HostRow(24, new { type = "tool_result", tool_use_id = "i1", content = "x" }, "r1"),
            Result(30, "r1"),
            Call(90, "i1", "Bash", new { command = "git worktree add -b feat/a ../a" }, isVirtual: true, ranBy: "r1", message: "v"), Result(90, "i1", "Preparing worktree (new branch 'feat/a')", isVirtual: true),
            Call(90, "i2", "Bash", new { command = "git worktree add -b feat/b ../b" }, isVirtual: true, ranBy: "r1", message: "v"), Result(90, "i2", isVirtual: true),
            Call(90, "i3", "Edit", new { file_path = Repo + @"\i.cs" }, isVirtual: true, ranBy: "r1", message: "v"), Result(90, "i3", isVirtual: true),
            Call(100, "p1", "Bash", new { command = "cd ../a && git commit -m one" }), Call(100, "p2", "Edit", new { file_path = Repo + @"\p.cs" }), Call(101, "p3", "Bash", new { command = "git push origin feat/a" }),
            Result(105, "p3"), Result(106, "p1", "[feat/a 2b3c4d5] one"), Result(107, "p2"),
            Answer(110, "text one", "long", 3), Answer(111, "text two", "long", 30), Prompt(120, "last prompt", Repo, "feat/z"),
        ];
        var bytes = Encoding.UTF8.GetBytes(string.Concat(lines.Select(l => l + "\n")));
        var random = new Random(seed);
        var path = _f.Dir[$"home/.claude/projects/{Slug}/{S1}.jsonl"];
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var cuts = Enumerable.Range(0, 60).Select(_ => random.Next(bytes.Length)).Append(bytes.Length).Order().ToList();
        int from = 0;
        foreach (var to in cuts)
        {
            using (var w = new FileStream(path, FileMode.Append)) w.Write(bytes, from, to - from);
            from = to;
            await _f.SyncFile(path);
        }
        using var once = new AgentRepos.Core.Storage.IndexStore(_f.Dir["once.db"]);
        await _f.Source.SyncAsync(once.ForAgent(AgentIds.Claude), SyncRequest.Everything, null, TestContext.Current.CancellationToken);
        Assert.Equal(Facts(once), Facts(_f.Store));
        Assert.Equal(3, _f.Edits(RepoKey));
    }

    [Fact]
    public async Task Cancel_and_large_files_do_not_lose_or_double_records()
    {
        var lines = new List<string> { Prompt(0, "many edits") };
        for (int i = 0; i < 6000; i++) { lines.Add(Call(i, "t" + i, "Edit", new { file_path = $@"{Repo}\f{i % 7}.cs" })); lines.Add(Result(i, "t" + i)); }
        _f.Main(S1, [.. lines]);
        for (int i = 0; i < 40; i++) _f.Main($"{i:x8}-1111-4111-8111-111111111111", Prompt(i, "small " + i), Answer(i, "ok", "m" + i));
        // Stops after the first commit, in the middle of the large file.
        using var stop = new CancellationTokenSource();
        int commits = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _f.Source.SyncAsync(new Hook(_f.Index, () => { if (++commits == 2) stop.Cancel(); }), SyncRequest.Everything, null, stop.Token));
        await _f.Sync();
        await _f.Sync();
        Assert.Equal((6000, 12001 + 40 * 2), (_f.Edits(RepoKey), _f.Uses(RepoKey)));
        Assert.Equal(6001, _f.Store.CountMessages(_f.Conversation(S1).Id, true));
        Assert.Equal(41, _f.Store.CountConversations(new()));
    }

    sealed class Hook(IAgentIndex inner, Action afterCommit) : IAgentIndex
    {
        public FileCursor? GetCursor(string path) => inner.GetCursor(path);
        public IReadOnlyDictionary<string, FileCursor> GetCursors(string prefix) => inner.GetCursors(prefix);
        public string? GetState(string key) => inner.GetState(key);
        public void Commit(ImportBatch batch) { inner.Commit(batch); lock (this) if (!batch.IsEmpty) afterCommit(); }
    }

    [Fact]
    public async Task Other_files_and_locked_files_are_left_alone()
    {
        _f.Main(S1, Prompt(0, "hello"));
        // Nobody else can open these. The reader must not try.
        using var a = Locked("home/.claude/.credentials.json");
        using var b = Locked("home/.claude.json");
        using var c = Locked("roaming/Claude/config.json");
        using var d = Locked("home/.claude/sessions/77.0a1b.key");
        using var busy = Locked($"home/.claude/projects/{Slug}/{S2}.jsonl");
        _f.Dir.Write($"home/.claude/projects/{Slug}/{S1}/tool-results/out.jsonl", Prompt(1, "from tool results") + "\n");
        _f.Dir.Write($"home/.claude/projects/{Slug}/notes.jsonl", Prompt(1, "from notes") + "\n");
        await _f.Sync();
        Assert.Equal(1, _f.Store.CountConversations(new()));
        Assert.Single(_f.Messages(S1));
        Assert.Empty(_f.Source.GetLiveSessions());

        FileStream Locked(string name)
        {
            var p = _f.Dir.Write(name, "{}");
            return new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.None);
        }
    }

    [Fact]
    public void Live_sessions_need_a_running_process_with_the_same_start_time()
    {
        using var me = System.Diagnostics.Process.GetCurrentProcess();
        var start = me.StartTime.ToFileTimeUtc();
        object File(string id, long procStart, string status) => new { pid = me.Id, sessionId = id, cwd = Repo, name = "Live one", status, procStart = procStart.ToString(), updatedAt = Ms(T), statusUpdatedAt = Ms(T) + 5 };
        var path = _f.Dir.Write($"home/.claude/sessions/{me.Id}.json", Text(File(S1, start, "busy")));
        _f.Dir.Write("home/.claude/sessions/notes.json", Text(File(S2, start, "busy")));
        _f.Dir.Write("home/.claude/sessions/2147483000.json", Text(File(S3, start, "busy")));
        var l = Assert.Single(_f.Source.GetLiveSessions());
        Assert.Equal((S1, "Live one", Repo, true, T.AddMilliseconds(5)), (l.SourceId, l.Title, l.Folder, l.Busy, l.UpdatedAt));
        System.IO.File.WriteAllText(path, Text(File(S1, start - TimeSpan.TicksPerHour, "idle")));
        System.IO.File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(5));
        Assert.Empty(_f.Source.GetLiveSessions());
    }

    [Fact]
    public void Foreign_wal_database_gets_no_side_files()
    {
        // Claude has no database. This guards the shared rule for the agents that have one.
        var db = _f.Dir["foreign/state.db"];
        Directory.CreateDirectory(Path.GetDirectoryName(db)!);
        using (var c = new SqliteConnection($"Data Source={db};Pooling=False"))
        {
            c.Open();
            using var k = c.CreateCommand();
            k.CommandText = "PRAGMA journal_mode=WAL; CREATE TABLE t(x); INSERT INTO t VALUES(42);";
            k.ExecuteNonQuery();
        }
        Assert.False(File.Exists(db + "-wal"));
        var x = ForeignDb.Read(db, c => { using var k = c.CreateCommand(); k.CommandText = "SELECT x FROM t"; var v = (long)k.ExecuteScalar()!; Assert.Equal(["state.db"], Directory.GetFiles(Path.GetDirectoryName(db)!).Select(Path.GetFileName)); return v; });
        Assert.Equal(42, x);
        Assert.Equal(["state.db"], Directory.GetFiles(Path.GetDirectoryName(db)!).Select(Path.GetFileName));
    }

    [Theory]
    [InlineData("[main 1a2b3c4] text", true)] [InlineData("[main (root-commit) 1a2b3c4d] text", true)] [InlineData("[detached HEAD 1a2b3c4] text", true)]
    [InlineData("array[0] = 1", false)] [InlineData("[main xyz] text", false)] [InlineData("Switched to a new branch 'x'", true)] [InlineData("Preparing worktree (new branch 'x')", true)] [InlineData("1234567] ", false)] [InlineData("", false)]
    public void Quick_search_finds_the_lines_of_git(string text, bool expected) => Assert.Equal(expected, TranscriptReader.HasGitProof(Encoding.UTF8.GetBytes(text)));
}
