using System.Diagnostics;
using AgentRepos.Core.Agents;

namespace AgentRepos.Tests.Agents;

public sealed class SecretTextTests
{
    [Theory]
    // keys and tokens
    [InlineData("Use the key sk-proj-AAAAAAAAAAAAAAAAAAAA now", "Use the key *** now")]
    [InlineData("$env:GH_TOKEN='ghp_CCCCCCCCCCCCCCCCCCCC'; gh pr list", "$env:GH_TOKEN='***'; gh pr list")]
    [InlineData("push with ghp_CCCCCCCCCCCCCCCCCCCC", "push with ***")]
    [InlineData("the token is eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0.abc_def-1", "the token is ***")]
    [InlineData("before\n-----BEGIN RSA PRIVATE KEY-----\nabcdef\n-----END RSA PRIVATE KEY-----\nafter", "before\n***\nafter")]
    [InlineData("cut: -----BEGIN PRIVATE KEY-----\nabcdef", "cut: ***")]
    // headers
    [InlineData("curl -H 'Authorization: Bearer abcdefghijklmnop'", "curl -H 'Authorization: Bearer ***'")]
    [InlineData("curl -H \"Authorization: Bearer abcdefghijklmnop.qrst\"", "curl -H \"Authorization: Bearer ***\"")]
    [InlineData("{\"authorization\":\"Basic dXNlcjpwYXNz\"}", "{\"authorization\":\"Basic ***\"}")]
    [InlineData("send bearer abcdef0123456789", "send bearer ***")]
    [InlineData("curl -H \"PRIVATE-TOKEN: abcd1234\"", "curl -H \"PRIVATE-TOKEN: ***\"")]
    // names with a value
    [InlineData("export API_KEY=abcd1234 && run", "export API_KEY=*** && run")]
    [InlineData("password=Hunter2secret", "password=***")]
    [InlineData("tool --password hunter22 --user me", "tool --password *** --user me")]
    [InlineData("tool --auth-token \"hunter22\" --x", "tool --auth-token \"***\" --x")]
    [InlineData("tool --token=abcdef0123 --x", "tool --token=*** --x")]
    [InlineData("connect Server=x;Password=hunter22;Pooling=false", "connect Server=x;Password=***;Pooling=false")]
    [InlineData("AccountName=x;AccountKey=abcd1234==;EndpointSuffix=y", "AccountName=x;AccountKey=***;EndpointSuffix=y")]
    [InlineData("{\"apiKey\": \"abcd1234\", \"a\": 1}", "{\"apiKey\": \"***\", \"a\": 1}")]
    [InlineData("{\\\"secret\\\":\\\"abcd1234\\\"}", "{\\\"secret\\\":\\\"***\"}")]
    [InlineData("password=true-love-42", "password=***")]
    [InlineData("token=null-1234 x", "token=*** x")]
    [InlineData("password=none.X1 x", "password=*** x")]
    // the value is on the next line
    [InlineData("Password:\nHunter2alpha", "Password:\n***")]
    [InlineData("Password:\r\n  Hunter2alpha\r\nUser: me", "Password:\r\n  ***\r\nUser: me")]
    [InlineData("token =\n\"abcd1234\"", "token =\n\"***\"")]
    // a value with spaces in quotes
    [InlineData("password: \"correct horse battery\", user: \"me\"", "password: \"***\", user: \"me\"")]
    [InlineData("pwd='it is \"my\" word' x", "pwd='***' x")]
    [InlineData("{\"password\": \"correct horse battery\", \"a\": 1}", "{\"password\": \"***\", \"a\": 1}")]
    [InlineData("password: \"none of these words\"", "password: \"***\"")]
    [InlineData("password: \"correct horse\nbattery", "password: \"*** horse\nbattery")]
    // commands with a password that has no name
    [InlineData("curl -u admin:Hunter2beta https://example.com/x", "curl -u admin:*** https://example.com/x")]
    [InlineData("curl.exe -sSu 'admin:my word' https://example.com/x", "curl.exe -sSu 'admin:***' https://example.com/x")]
    [InlineData("curl \"https://example.com/x?a=1&b=2\" --user \"admin:pw\" -o x", "curl \"https://example.com/x?a=1&b=2\" --user \"admin:***\" -o x")]
    [InlineData("curl -s https://example.com \\\n  -u admin:Hunter2beta", "curl -s https://example.com \\\n  -u admin:***")]
    [InlineData("docker login -u me -p Hunter2delta && git push", "docker login -u me -p *** && git push")]
    [InlineData("podman login example.com -p 'Hunter2 delta' -u me", "podman login example.com -p '***' -u me")]
    [InlineData("sshpass -p Hunter2 ssh me@host", "sshpass -p *** ssh me@host")]
    [InlineData("mysqldump -h db -P3306 -uroot -pHunter2 app > x.sql", "mysqldump -h db -P3306 -uroot -p*** app > x.sql")]
    [InlineData("$c = ConvertTo-SecureString \"Hunter2 x\" -AsPlainText -Force", "$c = ConvertTo-SecureString \"***\" -AsPlainText -Force")]
    [InlineData("ConvertTo-SecureString -AsPlainText -Force -String 'Hunter2'", "ConvertTo-SecureString -AsPlainText -Force -String '***'")]
    // logins and addresses
    [InlineData("git clone https://me:pass1234@example.com/x", "git clone https://***@example.com/x")]
    [InlineData("git clone https://me:secret@example.com/a.git && git push HTTPS://token@example.com/b", "git clone https://***@example.com/a.git && git push HTTPS://***@example.com/b")]
    [InlineData("curl -u me@example.com https://example.com", "curl -u *** https://example.com")]
    [InlineData("git -c user.email=someone@example.com commit", "git -c user.email=*** commit")]
    [InlineData("Write to jane.doe+x@mail.example.com, or <joe@163.com>.", "Write to ***, or <***>.")]
    public void Secrets_are_hidden_and_the_rest_stays(string text, string expected)
    {
        Assert.Equal(expected, SecretText.Hide(text));
        Assert.Equal(expected, SecretText.Hide(expected)); // readers and the store can both hide
        Assert.Equal("ab\ncd " + expected + "\n---", SecretText.Hide("ab\ncd " + text + "\n---").Replace(expected.StartsWith("cut", StringComparison.Ordinal) ? "cut: ***" : "\0", "cut: ***\n---"));
    }

    [Theory]
    [InlineData("git push git@github.com:me/app.git feat/x")]
    [InlineData("git clone ssh://git@example.com/a.git")]
    [InlineData("npm i demo@1.2.3 react@19.0.0-rc.next @types/node@22")]
    [InlineData("the icon logo@2x.png and git log origin/main@{1} stash@{0}")]
    [InlineData("curl https://example.com/a?mail=x@y https://example.com?q=x@y")]
    [InlineData("check the token count and --token-limit $n, 12,000 tokens")]
    [InlineData("a basic understanding of bearer authentication")]
    [InlineData("Task Run(string password, CancellationToken token: null)")]
    [InlineData("interface A { token: string; password?: undefined }")]
    [InlineData("Enter the password:\n\nThen go on. The secret is out.")]
    [InlineData("git -C $repo worktree add ../x -b feat/token-refresh")]
    [InlineData("git: new branch 'codex/fix-password-reset'")]
    [InlineData("task-sk-learn uses npm_config_registry and the class sk-spinner")]
    // no value, only the type or an empty value
    [InlineData("string token = string.Empty; string? password = null; password = null!; var x = (token: true, 1);")]
    [InlineData("await RunAsync(token: CancellationToken.None); type A = { password: string | null, token: string[] }")]
    [InlineData("def f(password=None, token=None): the default is token: none.")]
    [InlineData("{\\\"token\\\":\\\"null\\\"} and {\"token\": \"\", \"name\": \"a b c\"}")]
    [InlineData("Log(\"The password: \" + name + \" is wrong\"); url = \"?token=\" + t + \"&x=\";")]
    // a line break after the name, but no value
    [InlineData("if not token:\n    return\nif password:\n    check(password)\n")]
    [InlineData("if password:\n    pass")]
    [InlineData("inputs:\n  token:\n    description:\n      The token of the user\n  password:\n    type: string\n")]
    [InlineData("The password:\n```text\nx\n```\n<label>Password:\n</label>")]
    [InlineData("tool --user\n--token\n--verbose")]
    // -p and -u of other commands
    [InlineData("docker run --name mysql -p3306:3306 --user 1000:1000 -p 8080:80 mysql:8")]
    [InlineData("curl https://example.com && docker run --user app:staff x; mkdir -p src/app; git push -u origin feat/x:feat/x")]
    [InlineData("docker login --username me --password-stdin && docker run -p 8080:80 x")]
    [InlineData("find . -name mysql -print; ssh -p 2222 me; mysql -u root -p app; curl -u $LOGIN https://example.com")]
    [InlineData("ConvertTo-SecureString $text -AsPlainText")]
    public void Normal_text_is_not_changed(string text) => Assert.Same(text, SecretText.Hide(text));

    /// <summary>Half a password does not look like one any more. So it must be hidden before the text is cut.</summary>
    [Fact]
    public void A_title_or_command_that_is_cut_does_not_show_a_part_of_a_password()
    {
        foreach (var n in (int[])[20, 50, 60, 70, 90, 100])
        {
            var text = new string('x', n) + " https://me:" + new string('S', 60) + "@example.com/a.git and more text for the title " + new string('y', 200);
            foreach (var title in (string?[])[Core.Agents.Claude.ClaudeText.TitleFrom(text), Core.Agents.Codex.CodexText.FirstLine(text), Core.Agents.Cursor.ChatWriter.TitleFrom(text), Core.Agents.Antigravity.ConversationSummary.FirstLine(text)])
            {
                Assert.DoesNotContain("S", title);
                Assert.InRange(title!.Length, 40, 120);
            }
        }
        var command = "git -c a=" + new string('x', 170) + " push https://me:" + new string('S', 60) + "@example.com/a.git b";
        Assert.EndsWith("push https://***@example.com/a.git b", SecretText.Hide(GitCommandParser.Parse(command).Single().Text));
    }

    /// <summary>Each of these makes a careless expression start again at every character.</summary>
    [Fact]
    public void Long_lines_do_not_take_longer_than_their_length()
    {
        const int N = 400_000;
        string[] texts =
        [
            new('a', N), new('-', N), new('@', N), string.Concat(Enumerable.Repeat("a-", N / 2)), string.Concat(Enumerable.Repeat("a.b@", N / 4)), string.Concat(Enumerable.Repeat("a@b.", N / 4)),
            "@" + string.Concat(Enumerable.Repeat("ab.cd-", N / 6)), string.Concat(Enumerable.Repeat("://a", N / 4)) + "@", "://" + new string('a', N) + "@", string.Concat(Enumerable.Repeat("token ", N / 6)),
            string.Concat(Enumerable.Repeat("token=\"", N / 7)), string.Concat(Enumerable.Repeat("basic ", N / 6)), string.Concat(Enumerable.Repeat("sk-", N / 3)), "--" + string.Concat(Enumerable.Repeat("token-", N / 6)) + " x",
            string.Concat(Enumerable.Repeat("-----BEGIN A ", N / 13)), "Bearer " + new string('a', N), new string(' ', N) + "token" + new string(' ', N),
            string.Concat(Enumerable.Repeat("curl ", N / 5)), string.Concat(Enumerable.Repeat("curl &", N / 6)), string.Concat(Enumerable.Repeat("curl a \\\n ", N / 10)), string.Concat(Enumerable.Repeat("curl -u a:b ", N / 12)), string.Concat(Enumerable.Repeat("curl -u a", N / 9)), string.Concat(Enumerable.Repeat("mysql -a", N / 8)), string.Concat(Enumerable.Repeat("docker login ", N / 13)),
            string.Concat(Enumerable.Repeat("curl -u ", N / 8)) + new string('a', N), string.Concat(Enumerable.Repeat("password:\n", N / 10)), "password:\n" + new string('a', N) + " x", "token=\"" + new string('a', N),
            string.Concat(Enumerable.Repeat("token='a token=\"b ", N / 18)), string.Concat(Enumerable.Repeat("ConvertTo-SecureString -a ", N / 26))
        ];
        foreach (var t in texts)
        {
            var clock = Stopwatch.StartNew();
            SecretText.Hide(t);
            TestContext.Current.TestOutputHelper!.WriteLine($"{clock.ElapsedMilliseconds} ms {t[..20]}");
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"{t[..20]}: {clock.Elapsed}");
        }
    }

    /// <summary>The first run reads about 900,000 messages.</summary>
    [Fact(Explicit = true)]
    public void Speed()
    {
        var random = new Random(3);
        string[] parts = ["The build is green, ", "I changed the file src/App/Widget.cs and ", "`var token = await GetAsync(ct);` ", "{\"name\": \"x\", \"value\": 12, \"key\": \"a\"} ", "see https://example.com/docs/a?b=c ", "\n| a | b |\n|---|---|\n",
            "git commit -m \"x\" ", "tokens: 1200 of 200000, ", "public sealed record A(string Name, CancellationToken Token);\n", "npm i @types/node@22 ", "the basic idea ", "password reset page ", "D:\\src\\app\\bin ", "\n    if (x is null) return;\n", "[1,2,3] ", "and so on. "];
        var texts = Enumerable.Range(0, 100_000).Select(_ => string.Concat(Enumerable.Range(0, random.Next(1, 25)).Select(_ => parts[random.Next(parts.Length)]))).ToArray();
        long chars = texts.Sum(t => (long)t.Length);
        for (int i = 0; i < 4; i++)
        {
            var clock = Stopwatch.StartNew();
            int hidden = texts.Count(t => !ReferenceEquals(t, SecretText.Hide(t)));
            TestContext.Current.TestOutputHelper!.WriteLine($"{texts.Length} texts, {chars / 1000} K characters, {hidden} changed: {clock.ElapsedMilliseconds} ms, {clock.Elapsed.TotalMicroseconds / texts.Length:0.00} µs each");
        }
    }
}
