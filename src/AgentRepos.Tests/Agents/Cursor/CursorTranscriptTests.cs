using AgentRepos.Core.Agents.Cursor;
using AgentRepos.Core.Model;
using static AgentRepos.Tests.Agents.Cursor.CursorFixture;

namespace AgentRepos.Tests.Agents.Cursor;

/// <summary>Chats that only have a transcript: the command line of Cursor, and chats that its database lost.</summary>
public sealed class CursorTranscriptTests : IDisposable
{
    const string Meta = """{"schemaVersion":1,"createdAtMs":1781524800000,"updatedAtMs":1781528400000,"hasConversation":true,"cwd":"D:\\src\\app"}""";
    static readonly DateTimeOffset Created = DateTimeOffset.FromUnixTimeMilliseconds(1781524800000);
    readonly CursorFixture _f = new();
    public void Dispose() => _f.Dispose();

    string Folder(string file) => Path.GetDirectoryName(file)!;

    [Fact]
    public async Task Command_line_chat_has_folder_times_and_only_the_words_of_the_user()
    {
        _f.CommandLineChat("D:\\src\\app", "cli-chat", Meta);
        var path = _f.Transcript("d-src-app", "cli-chat",
            Ask("fix the parser", "Monday, Jun 15, 2026, 2:05 PM (UTC+2)")
            + Line("assistant", Say("I look at it"), Use("Shell", new { command = "git worktree add -b fix ../fix", working_directory = "D:\\src\\app", description = "x" }), Use("StrReplace", new { path = "D:\\src\\app\\p.cs", old_string = "secret old", new_string = "secret new" }))
            + Line("user", Say("<timestamp>Monday, Jun 15, 2026, 2:09 PM (UTC+2)</timestamp>\n<system_notification>a task ended</system_notification>\n<user_query>Tell the user</user_query>"))
            + Line("user", Say("<available_subagent_types>\n<slug>x</slug>\n</available_subagent_types>"))
            + """{"type":"turn_ended","status":"completed"}""" + "\n");
        File.SetLastWriteTimeUtc(path, Created.AddHours(1).UtcDateTime);
        await _f.Sync();
        var c = Assert.Single(_f.Chats);
        Assert.Equal(("fix the parser", "D:\\src\\app", Created, Created.AddHours(1), TokenCoverage.NotRecorded), (c.Title, c.Folder, c.StartedAt!.Value, c.LastActiveAt!.Value, c.Coverage));
        Assert.Equal(TranscriptImporter.CliNote, c.Note);
        Assert.Equal(["fix the parser", "I look at it", "Shell: git worktree add -b fix ../fix", "Edit: D:\\src\\app\\p.cs"], _f.Texts("cli-chat"));
        var asked = new DateTimeOffset(2026, 6, 15, 12, 5, 0, TimeSpan.Zero);
        Assert.Equal([asked, null, null, null], _f.Messages("cli-chat").Select(m => m.At));
        // The command has no time of its own. It ran in this turn.
        var a = Assert.Single(_f.Index.GetRefActions());
        Assert.Equal(("fix", "d:/src/fix", asked, asked.AddMinutes(4), (bool?)null), (a.Branch, a.PathKey, a.StartedAt!.Value, a.EndedAt!.Value, a.Succeeded));
        Assert.Equal(1, Assert.Single(_f.Index.GetEdits("d:/src/app", [])).Count);
    }

    [Fact]
    public async Task Appended_lines_are_added_once_and_an_incomplete_line_waits()
    {
        _f.CommandLineChat("D:\\src\\app", "cli-grow", Meta);
        var edit = Line("assistant", Use("Write", new { path = "D:/src/app/a.cs", contents = "x" }));
        var path = _f.Transcript("d-src-app", "cli-grow", Ask("one") + edit + edit[..30]);
        await _f.Sync();
        Assert.Equal(["one", "Write: D:/src/app/a.cs"], _f.Texts("cli-grow"));
        File.AppendAllText(path, edit[30..] + "{ damaged }\n" + Line("assistant", Say("two")).TrimEnd());
        await _f.SyncChanged(Folder(path));
        Assert.Equal(["one", "Write: D:/src/app/a.cs", "Write: D:/src/app/a.cs", "two"], _f.Texts("cli-grow"));
        File.AppendAllText(path, "\n" + Ask("three"));
        await _f.SyncChanged(Folder(path));
        await _f.Sync();
        Assert.Equal(["one", "two", "three"], _f.Texts("cli-grow", false));
        Assert.Equal(2, Assert.Single(_f.Index.GetEdits("d:/src/app", [])).Count);
        Assert.Equal(1, Assert.Single(_f.Index.GetSessions("d:/src/app", [])).Count);
        Assert.Equal("one", _f.Chat("cli-grow").Title);
    }

    [Theory]
    [InlineData(true)] [InlineData(false)]
    public async Task Rewritten_file_replaces_the_old_text(bool longer)
    {
        var path = _f.Transcript("d-src-app", "cli-new", Ask("old question") + Line("assistant", Say("old answer")));
        await _f.Sync();
        File.WriteAllText(path, Ask("new") + (longer ? Line("assistant", Say(new string('x', 500))) : ""));
        await _f.SyncChanged(Folder(path));
        Assert.Equal("new", _f.Texts("cli-new")[0]);
        Assert.Equal(longer ? 2 : 1, _f.Texts("cli-new").Length);
        Assert.Empty(_f.Index.Search("old", new(), 10));
    }

    [Fact]
    public async Task Chat_without_meta_takes_the_folder_of_the_chat_beside_it()
    {
        _f.CommandLineChat("D:\\src\\app", "cli-first", Meta);
        _f.CommandLineChat("D:\\src\\app", "cli-second", null);
        _f.CommandLineChat("D:\\src\\other", "cli-third", null);
        foreach (var id in (string[])["cli-first", "cli-second", "cli-third"]) _f.Transcript("d-src", id, Ask("hello"));
        await _f.Sync();
        Assert.Equal(["D:\\src\\app", "D:\\src\\app", null], new[] { "cli-first", "cli-second", "cli-third" }.Select(i => _f.Chat(i).Folder));
        Assert.True(File.Exists(Directory.GetFiles(_f.Dir["home/.cursor/chats"], "store.db", SearchOption.AllDirectories)[0]));
    }

    [Fact]
    public async Task Chat_in_two_folders_takes_the_newest_every_time()
    {
        var later = Meta.Replace("src\\\\app", "src\\\\other").Replace("1781528400000", "1781528500000");
        for (int i = 0; i < 12; i++)
        {
            _f.CommandLineChat("D:\\src\\app", "cli-twice-" + i, i % 2 == 0 ? Meta : later.Replace("other", "app"));
            _f.CommandLineChat("D:\\src\\other", "cli-twice-" + i, i % 2 == 0 ? later : Meta.Replace("src\\\\app", "src\\\\other"));
            _f.Transcript("d-src", "cli-twice-" + i, Ask("hello"));
        }
        await _f.Sync();
        Assert.All(_f.Chats, c => Assert.Equal(int.Parse(c.SourceId[10..]) % 2 == 0 ? "D:\\src\\other" : "D:\\src\\app", c.Folder));
        long version = _f.Index.Version;
        for (int i = 0; i < 20; i++) await _f.Sync();
        Assert.Equal((12, version), (_f.Chats.Count, _f.Index.Version));
    }

    [Fact]
    public async Task Changed_meta_updates_the_chat_without_reading_the_text_again()
    {
        _f.CommandLineChat("D:\\src\\app", "cli-title", Meta);
        _f.Transcript("d-src-app", "cli-title", Ask("hello"));
        await _f.Sync();
        _f.CommandLineChat("D:\\src\\app", "cli-title", Meta.Replace("\"cwd\"", "\"title\":\"A better title\",\"cwd\"").Replace("1781528400000", "1813060800000"));
        await _f.SyncChanged(_f.Dir["home/.cursor/chats"]);
        var c = Assert.Single(_f.Chats);
        Assert.Equal(("A better title", DateTimeOffset.FromUnixTimeMilliseconds(1813060800000), 1), (c.Title, c.LastActiveAt!.Value, c.UserMessages));
    }

    [Fact]
    public async Task Chat_in_the_database_is_not_read_twice()
    {
        const string id = "chat-both";
        _f.Write(w => { w.Header(id, new { name = "x" }, T); w.Part(id, 0, "u1"); w.Bubble(id, "u1", CursorRows.User("question", T)); });
        var path = _f.Transcript("d-src-app", id, Ask("question") + Line("assistant", Say("answer")));
        await _f.Sync();
        Assert.Equal(["question"], _f.Texts(id));
        // A report about the transcript says that the chat has news. The time of the chat did not change.
        _f.Write(w => { w.Part(id, 0, "u1", "a1"); w.Bubble(id, "a1", CursorRows.Says("answer", T)); });
        await _f.SyncChanged(Folder(path));
        Assert.Equal(["question", "answer"], _f.Texts(id));
    }

    [Fact]
    public async Task Transcript_fills_a_chat_that_has_no_messages_in_the_database_until_they_arrive()
    {
        const string id = "chat-lost";
        _f.Write(w => w.Header(id, new { name = "Title of the database" }, T, T.AddMinutes(3)));
        _f.Transcript("d-src-app", id, Ask("only in the transcript") + Line("assistant", Use("Write", new { path = "D:/src/app/a.cs" })));
        await _f.Sync();
        var c = _f.Chat(id);
        Assert.Equal(("Title of the database", T.AddMinutes(3), 1, TranscriptImporter.LostNote), (c.Title, c.LastActiveAt!.Value, c.UserMessages, c.Note));
        long version = _f.Index.Version;
        await _f.Sync();
        Assert.Equal(version, _f.Index.Version);

        _f.Write(w => { w.Header(id, new { name = "x" }, T, T.AddMinutes(4)); w.Part(id, 0, "u1"); w.Bubble(id, "u1", CursorRows.User("now in the database", T)); });
        await _f.Sync();
        Assert.Equal(["now in the database"], _f.Texts(id));
        Assert.Empty(_f.Index.GetEdits("d:/src/app", []));
    }

    [Fact]
    public async Task Same_chat_in_two_project_folders_counts_once()
    {
        const string id = "chat-moved";
        var all = Ask("one") + Line("assistant", Say("two"));
        var shorter = _f.Transcript("d-a", id, Ask("one"));
        var longer = _f.Transcript("d-b", id, all);
        await _f.Sync();
        Assert.Equal(["one", "two"], _f.Texts(id));
        File.SetLastWriteTimeUtc(shorter, DateTime.UtcNow.AddMinutes(1));
        await _f.SyncChanged(Folder(shorter));
        Assert.Equal(["one", "two"], _f.Texts(id));
        File.AppendAllText(shorter, Line("assistant", Say("two")) + Ask("three"));
        await _f.SyncChanged(Folder(shorter));
        Assert.Equal(["one", "two", "three"], _f.Texts(id));
        Assert.Equal(all.Length, new FileInfo(longer).Length);
    }

    [Fact]
    public async Task Subagent_transcript_belongs_to_the_folder_name_above()
    {
        _f.Transcript("d-src-app", "main-chat", Ask("start"));
        var sub = _f.Transcript("d-src-app", "sub-chat", Ask("help"), "main-chat");
        await _f.Sync();
        var c = Assert.Single(_f.Chats);
        Assert.Equal(("main-chat", 1), (c.SourceId, c.Subagents));
        File.AppendAllText(sub, Line("assistant", Say("done")));
        await _f.SyncChanged(Folder(sub));
        Assert.Equal(1, Assert.Single(_f.Index.GetSubagents(c.Id)).AssistantMessages);
    }

    [Fact]
    public async Task Folder_name_of_the_project_is_compared_with_known_folders()
    {
        _f.CommandLineChat("D:\\src\\My.App", "cli-known", Meta.Replace("src\\\\app", "src\\\\My.App"));
        _f.Transcript("D-src-My-App", "lost-chat", Ask("no other hint"));
        _f.Transcript("D-src-unknown", "another-chat", Ask("no other hint"));
        await _f.Sync();
        Assert.Equal("D:\\src\\My.App", _f.Chat("lost-chat").Folder);
        Assert.Null(_f.Chats.Single(c => c.SourceId == "another-chat").Folder);
    }

    [Fact]
    public async Task Copies_of_the_daemon_and_other_files_are_ignored()
    {
        _f.Dir.Write("home/.grok/agent-host-daemon/sessions/copy-chat/meta.json", """{"sessionId":"copy-chat","title":"copy"}""");
        _f.Dir.Write("home/.cursor/projects/d-src-app/mcp-auth.json", "{}");
        _f.Dir.Write("home/.cursor/projects/d-src-app/agent-transcripts/chat-x/compaction/1.md", "text");
        _f.Dir.Write("home/.cursor/projects/d-src-app/terminals/1.jsonl", Ask("not a transcript"));
        await _f.Sync();
        await _f.SyncChanged(_f.Dir["home/.cursor/projects/d-src-app/terminals"], _f.Dir["home/.grok"], _f.Dir["home"], "D:/elsewhere");
        Assert.Empty(_f.Chats);
        Assert.DoesNotContain(_f.Source.Watches, w => w.Path.Contains(".grok"));
    }

    [Fact]
    public async Task Live_command_line_chat_is_busy_until_the_turn_ends()
    {
        _f.CommandLineChat("D:\\src\\app", "cli-live", Meta);
        var path = _f.Transcript("d-src-app", "cli-live", Ask("work"));
        _f.Now = File.GetLastWriteTimeUtc(path).AddSeconds(5);
        await _f.Sync();
        var s = Assert.Single(_f.Source.GetLiveSessions());
        Assert.Equal(("cli-live", "work", "D:\\src\\app", true), (s.SourceId, s.Title, s.Folder, s.Busy));

        File.AppendAllText(path, """{"type":"turn_ended","status":"completed"}""" + "\n");
        _f.Now = File.GetLastWriteTimeUtc(path).AddSeconds(5);
        var again = _f.NewSource();
        await again.SyncAsync(_f.Index.ForAgent(AgentIds.Cursor), SyncRequest.Everything, null, TestContext.Current.CancellationToken);
        Assert.False(Assert.Single(again.GetLiveSessions()).Busy);
        _f.Now = _f.Now.AddHours(1);
        Assert.Empty(_f.NewSource().GetLiveSessions());
    }

    [Theory]
    [InlineData("Monday, Sep 28, 2026, 3:14 PM (UTC+2)", "2026-09-28T13:14:00Z")]
    [InlineData("Thursday, Oct 1, 2026, 12:05 AM (UTC-3)", "2026-10-01T03:05:00Z")]
    [InlineData("Thursday, Oct 1, 2026, 12:05 PM (UTC+5:30)", "2026-10-01T06:35:00Z")]
    [InlineData("Thursday, Oct 1, 2026, 9:05 AM (UTC)", "2026-10-01T09:05:00Z")]
    [InlineData("Thursday, Xyz 1, 2026, 9:05 AM (UTC)", null)]
    [InlineData("Thursday, Feb 31, 2026, 9:05 AM (UTC)", null)]
    [InlineData("soon", null)]
    public void Time_before_a_question(string text, string? expected) =>
        Assert.Equal(expected is null ? null : DateTimeOffset.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), HumanText.TimeOf($"<timestamp>{text}</timestamp>\n<user_query>x</user_query>"));

    [Theory]
    [InlineData("<user_query>\nhello\n</user_query>", "hello")]
    [InlineData("<attached_files>a.cs</attached_files>\n<user_query>see <user_query> tag</user_query> here</user_query>", "see <user_query> tag</user_query> here")]
    [InlineData("<user_query>cut", "cut")]
    [InlineData("<user_query> </user_query>", null)]
    [InlineData("<timestamp>x</timestamp>", null)]
    [InlineData("<system_reminder>x</system_reminder>", null)]
    [InlineData("<div> is not centered", "<div> is not centered")]
    [InlineData("plain text", "plain text")]
    public void Words_of_the_user(string text, string? expected) => Assert.Equal(expected, HumanText.Clean(text));

    [Theory]
    [InlineData("D:\\Source.Code\\My_App", "d-source-code-my-app")]
    [InlineData("/d:/x/all.code-workspace", "d-x-all-code-workspace")]
    public void Project_folder_name(string path, string slug) => Assert.Equal(slug, CursorFiles.Slug(path));

    [Theory]
    [InlineData("curl -H \"Authorization: Bearer abcdef0123456789\" https://x.test", "Shell: curl -H \"Authorization: Bearer ***\" https://x.test")]
    [InlineData("git push https://me:abcdef@host.test/r.git", "Shell: git push https://***@host.test/r.git")]
    [InlineData("tool --token=abcdef0123 --x", "Shell: tool --token=*** --x")]
    [InlineData("echo a\n  echo b", "Shell: echo a echo b")]
    public void Tool_line_is_short_and_has_no_secrets(string command, string expected) =>
        Assert.Equal(expected, CursorTool.Line("Shell", ToolKind.Shell, new ToolArgs { Command = command }));
}
