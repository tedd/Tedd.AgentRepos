using System.Diagnostics;
using AgentRepos.Core.Git;
using AgentRepos.Core.Model;

namespace AgentRepos.Tests.Git;

public sealed class GitRunnerTests : IDisposable
{
    readonly TestFolder _dir = new();
    public void Dispose() => _dir.Dispose();
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Finds_the_real_program_and_not_the_launcher()
    {
        var exe = GitRunner.Locate();
        Assert.NotNull(exe);
        Assert.True(new FileInfo(exe).Length > 1_000_000, exe);
    }

    [Fact]
    public async Task Missing_git_is_an_error_with_a_clear_text()
    {
        var repo = new GitRepo(_dir);
        repo.Commit("one", ("a.txt", "1"));
        var s = await new RepoReader(_dir["scratch"], new GitRunner(null)).ReadAsync(repo.Config(), null, RefreshScope.Everything, new MemoryCache(), Ct);
        Assert.Equal(RepoState.Error, s.State);
        Assert.Contains("not installed", s.Error);
    }

    [Fact]
    public async Task Calls_are_read_only_and_do_not_inherit_git_variables()
    {
        Environment.SetEnvironmentVariable("GIT_AGENTREPOS_TEST", "1");
        var r = await new GitRunner().RunAsync(_dir.Path, ["-c", "alias.show-env=!env", "show-env"], ct: Ct);
        var env = r.Out.Split('\n').Select(l => l.TrimEnd('\r')).ToHashSet();
        Assert.True(r.Ok, r.Err);
        Assert.DoesNotContain("GIT_AGENTREPOS_TEST=1", env);
        foreach (var v in (string[])["GIT_OPTIONAL_LOCKS=0", "GIT_NO_LAZY_FETCH=1", "GIT_TERMINAL_PROMPT=0", "LC_ALL=C"]) Assert.Contains(v, env);
        Assert.Contains(env, v => v.StartsWith("GIT_CONFIG_PARAMETERS=", StringComparison.Ordinal) && v.Contains("core.fsmonitor") && v.Contains("false"));
    }

    [Fact]
    public async Task Cancel_stops_git_and_its_children()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var git = new GitRunner();
        var call = git.RunAsync(_dir.Path, ["-c", "alias.slow=!sleep 8; echo x > marker.txt", "slow"], ct: stop.Token);
        await Task.Delay(1500, Ct);
        var t = Stopwatch.StartNew();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        Assert.True(t.Elapsed < TimeSpan.FromSeconds(6), t.Elapsed.ToString());
        await Task.Delay(8000, Ct);
        Assert.False(File.Exists(_dir["marker.txt"]));
    }

    [Fact]
    public async Task A_call_that_takes_too_long_ends_with_a_timeout() =>
        await Assert.ThrowsAsync<TimeoutException>(() => new GitRunner().RunAsync(_dir.Path, ["-c", "alias.slow=!sleep 30", "slow"], timeout: TimeSpan.FromSeconds(1), ct: Ct));

    [Fact]
    public async Task At_most_eight_processes_at_the_same_time()
    {
        var t = Stopwatch.StartNew();
        await Task.WhenAll(Enumerable.Range(0, 17).Select(_ => new GitRunner().RunAsync(_dir.Path, ["-c", "alias.slow=!sleep 0.4", "slow"], ct: Ct)));
        Assert.True(t.Elapsed > TimeSpan.FromSeconds(1.2), t.Elapsed.ToString());
    }

    [Fact]
    public async Task A_process_that_may_write_only_to_one_folder()
    {
        var repo = new GitRepo(_dir); repo.Commit("one", ("a.txt", "text"));
        LowIntegrityProcess.CreateWritableFolder(_dir["scratch"]);
        Task<GitResult> Run(string? input, params string[] args) => new GitRunner().RunAsync(repo.Path, args, input, lowIntegrity: true, ct: Ct);
        Assert.Equal((0, "text"), (await Run(null, "cat-file", "blob", "HEAD:a.txt") is var r ? (r.ExitCode, r.Out) : default));
        Assert.Equal(repo.Run("rev-parse", "HEAD:a.txt"), (await Run("text", "hash-object", "--stdin")).Out.TrimEnd());
        foreach (var write in (string[][])[["branch", "new"], ["hash-object", "-w", "--stdin"], ["config", "a.b", "c"], ["init", "-q", "../elsewhere"]]) Assert.NotEqual(0, (await Run("new text", write)).ExitCode);
        Assert.Equal("", repo.Run("branch", "--list", "new"));
        Assert.False(Directory.Exists(_dir["elsewhere"]));
        Assert.Equal(0, (await Run(null, "init", "-q", "../scratch/inner/repo")).ExitCode);
        Assert.True(File.Exists(_dir["scratch/inner/repo/.git/HEAD"]));
    }

    [Fact]
    public void Only_drives_with_access_rights_are_protected()
    {
        Assert.True(LowIntegrityProcess.Protects(_dir.Path));
        Assert.False(LowIntegrityProcess.Protects("relative"));
        foreach (var d in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady && d.DriveFormat is ("FAT32" or "exFAT"))) Assert.False(LowIntegrityProcess.Protects(d.Name)); // no network drives: a test must not use the network
    }

    [Theory]
    [InlineData("a", "a")] [InlineData("", "\"\"")] [InlineData("a b", "\"a b\"")] [InlineData("a b\\", "\"a b\\\\\"")] [InlineData("a\\b c", "\"a\\b c\"")] [InlineData("a\\\"b", "\"a\\\\\\\"b\"")]
    public void Arguments_with_spaces_and_quotes(string arg, string expected) => Assert.Equal(expected, LowIntegrityProcess.Quote(arg));

    [Fact]
    public async Task A_missing_folder_is_not_reported_as_missing_git() =>
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => new GitRunner().RunAsync(_dir["nothing"], ["status"], ct: Ct));

    [Fact]
    public async Task Git_does_not_take_a_repository_further_up()
    {
        var outer = new GitRepo(_dir);
        var inner = outer.Write("inner/x.txt", "x");
        var r = await new GitRunner().RunAsync(Path.GetDirectoryName(inner)!, ["rev-parse", "--git-dir"], ct: Ct);
        Assert.Contains("not a git repository", r.Err);
    }
}
