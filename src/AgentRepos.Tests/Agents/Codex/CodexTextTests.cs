using AgentRepos.Core.Agents.Codex;

namespace AgentRepos.Tests.Agents.Codex;

public class CodexTextTests
{
    [Theory]
    [InlineData("plain question", "plain question")]
    [InlineData("# Files mentioned by the user:\n\n## a.txt: D:/a.txt\n\n## My request:\nfix the parser\n", "fix the parser")]
    [InlineData("# Files pasted by the user:\n\n## x\n\n## My request for Codex:\r\nfix it", "fix it")]
    [InlineData("# Context from my IDE setup:\n\n## Open tabs:\n- a.cs\n\n## My request for Codex:\nrename it", "rename it")]
    [InlineData("<in-app-browser-context source=\"ambient-ui-state\">\n# In app browser:\n- tab\n</in-app-browser-context>\n\n## My request:\nlook here", "look here")]
    [InlineData("# Files mentioned by the user:\nx\n<in-app-browser-context a=\"b\">y</in-app-browser-context>\n## My request:\nboth", "both")]
    [InlineData("<send_user_message_question_reply>\n[{\"questionItemId\":\"i\",\"question\":\"Which one?\",\"answer\":\"the first\"},{\"answer\":\"yes\"}]\n</send_user_message_question_reply>", "the first\nyes")]
    [InlineData("<send_user_message_question_reply>not json</send_user_message_question_reply>", null)]
    [InlineData("", null)]
    // Text of the user that looks like a wrapper stays whole.
    [InlineData("at Foo.<RunAsync>d__1.MoveNext()\n## My request:\nx", "at Foo.<RunAsync>d__1.MoveNext()\n## My request:\nx")]
    [InlineData("<div class=\"a\">why is this blue?</div>", "<div class=\"a\">why is this blue?</div>")]
    [InlineData("# Files mentioned by the user: this is my own heading", "# Files mentioned by the user: this is my own heading")]
    public void Only_the_text_of_the_person_is_kept(string text, string? user) => Assert.Equal(new UserText(user, null), CodexText.Parse(text));

    [Fact]
    public void Text_that_no_person_wrote_becomes_a_notice()
    {
        Assert.Equal(new(null, "A scheduled automation started this turn."), CodexText.Parse("<heartbeat>\n<automation_id>a</automation_id><instructions>do the round</instructions></heartbeat>"));
        Assert.Equal(new(null, "Message from another Codex conversation: check it"), CodexText.Parse("<codex_delegation><source_thread_id>x</source_thread_id><input>check it</input></codex_delegation>"));
        Assert.Equal(new(null, CodexText.OnlyAttachment), CodexText.Parse("# Files mentioned by the user:\n\n## a.png: D:/a.png\n\n## My request:\n"));
    }

    [Fact]
    public void A_voice_request_keeps_the_spoken_words()
    {
        const string s = "<realtime_delegation>\n<input>Worded by a model</input>\n<transcript_delta>user: please add a button\nand a label\nassistant: sure\nuser: thanks</transcript_delta>\n</realtime_delegation>";
        Assert.Equal(new("please add a button\nand a label\nthanks", "Request from the voice session: Worded by a model"), CodexText.Parse(s));
        Assert.Equal(new(null, "Request from the voice session: Worded by a model"), CodexText.Parse(s, hasTranscript: true));
        Assert.Equal(new("go on", null), CodexText.Parse("<realtime_delegation><source>transcript_tail_flush</source><input>fixed text</input><transcript_delta>user: go on</transcript_delta></realtime_delegation>"));
        Assert.Equal(default, CodexText.Parse("<realtime_delegation><source>transcript_tail_flush</source><input>fixed text</input><transcript_delta>assistant: bye</transcript_delta></realtime_delegation>"));
    }

    [Theory]
    [InlineData("\"C:\\Program Files\\PowerShell\\7\\pwsh.exe\" -Command 'git status'", "git status")]
    [InlineData("\"C:\\Windows\\System32\\cmd.exe\" /c \"git switch -c a\"", "git switch -c a")]
    [InlineData("bash -lc 'git status'", "git status")]
    [InlineData("git commit -m 'x'", "git commit -m 'x'")]
    [InlineData("echo \"x\"", "echo \"x\"")]
    public void The_shell_around_a_script_is_removed(string command, string script) => Assert.Equal(script, CodexText.Script(command));

    [Theory]
    [InlineData("https://me:secret@example.com/me/app.git", "https://example.com/me/app.git")]
    [InlineData("https://example.com/me/app.git", "https://example.com/me/app.git")]
    [InlineData("https://example.com/me/a@b", "https://example.com/me/a@b")]
    [InlineData("git@example.com:me/app.git", "git@example.com:me/app.git")]
    [InlineData(null, null)]
    public void A_remote_url_is_stored_without_login(string? url, string? stored) => Assert.Equal(stored, CodexText.WithoutLogin(url));

    [Theory]
    [InlineData("git clone https://me:secret@example.com/a.git && git push HTTPS://token@example.com/b", "git clone https://example.com/a.git && git push HTTPS://example.com/b")]
    [InlineData("git clone ssh://git@example.com/a.git", "ssh")]
    [InlineData("curl https://example.com/a?mail=x@y https://example.com?q=x@y", "same")]
    [InlineData("git log origin/main@{1}", "same")]
    public void Commands_are_stored_without_logins(string command, string stored) =>
        Assert.Equal(stored is "same" or "ssh" ? command : stored, CodexText.WithoutLogins(command));

    [Theory]
    [InlineData("[main 1a2b3c4] text", true)] [InlineData("[main (root-commit) 1a2b3c4] text", true)] [InlineData("Switched to a new branch 'x'", true)] [InlineData("Preparing worktree (new branch 'x')", true)]
    [InlineData("[main] text", false)] [InlineData("[1a2b3c4] text", false)] [InlineData("a[0] = 1; b[12] = 2", false)] [InlineData("", false)]
    public void Output_is_decoded_only_when_git_printed_something(string output, bool expected) => Assert.Equal(expected, CodexItems.HasGitText(System.Text.Encoding.UTF8.GetBytes(output)));
}
