using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using AgentRepos.Core.Git;
using AgentRepos.Core.Model;

namespace AgentRepos.Tests.Git;

/// <summary>A scratch repository made by the real git, without the configuration of this computer. Each command is one minute later than the last one.</summary>
public sealed class GitRepo
{
    public static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    readonly TestFolder _dir;
    int _minutes;
    public string Path { get; }
    public string Git => System.IO.Path.Combine(Path, ".git");
    public DateTimeOffset Now => Start.AddMinutes(_minutes);

    public GitRepo(TestFolder dir, string name = "repo", bool create = true, string format = "files")
    {
        (_dir, Path) = (dir, dir[name]);
        Directory.CreateDirectory(Path);
        if (create) Run("init", "-q", "-b", "main", "--ref-format=" + format);
    }

    public static Dictionary<string, string> Environment(TestFolder dir)
    {
        var empty = dir["empty.gitconfig"];
        if (!File.Exists(empty)) File.WriteAllText(empty, "[maintenance]\n\tauto = false\n"); // else git removes the old lines of the logs
        return new() { ["GIT_CONFIG_GLOBAL"] = empty, ["GIT_CONFIG_NOSYSTEM"] = "1" };
    }

    /// <summary>The reader under test, also without the configuration of this computer.</summary>
    public static RepoReader Reader(TestFolder dir, out GitRunner git, params (string Key, string Value)[] env)
    {
        var e = Environment(dir);
        foreach (var (k, v) in env) e[k] = v;
        git = new GitRunner(GitRunner.Locate(), e) { Patience = 10 };
        return new(dir["scratch"], git);
    }

    public static RepoReader Reader(TestFolder dir) => Reader(dir, out _);

    public string Run(params string[] args) => RunIn(Path, args);

    public string RunIn(string folder, params string[] args)
    {
        _minutes++;
        var psi = new ProcessStartInfo(GitRunner.Locate()!)
        {
            WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = new UTF8Encoding(false)
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        foreach (var k in psi.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToList()) psi.Environment.Remove(k);
        foreach (var (k, v) in Environment(_dir)) psi.Environment[k] = v;
        psi.Environment["GIT_AUTHOR_NAME"] = psi.Environment["GIT_COMMITTER_NAME"] = "Test Person";
        psi.Environment["GIT_AUTHOR_EMAIL"] = psi.Environment["GIT_COMMITTER_EMAIL"] = "person@example.invalid";
        psi.Environment["GIT_AUTHOR_DATE"] = psi.Environment["GIT_COMMITTER_DATE"] = Now.ToUnixTimeSeconds() + " +0000";
        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEndAsync();
        var o = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return p.ExitCode == 0 ? o.TrimEnd('\n') : throw new InvalidOperationException($"git {string.Join(' ', args)}: {err.Result}");
    }

    public string Write(string file, string text, string? folder = null)
    {
        var p = System.IO.Path.Combine(folder ?? Path, file);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(p)!);
        File.WriteAllText(p, text);
        return p;
    }

    /// <summary>Writes the files and commits them. Returns the commit id.</summary>
    public string Commit(string message, params (string File, string Text)[] files) => CommitIn(Path, message, files);

    public string CommitIn(string folder, string message, params (string File, string Text)[] files)
    {
        foreach (var (f, t) in files) Write(f, t, folder);
        RunIn(folder, "add", "-A");
        RunIn(folder, "commit", "-q", "--allow-empty", "-m", message);
        return RunIn(folder, "rev-parse", "HEAD");
    }

    /// <summary>A second repository as "origin", with main pushed.</summary>
    public string AddOrigin()
    {
        var bare = _dir["origin.git"];
        Directory.CreateDirectory(bare);
        RunIn(bare, "init", "-q", "--bare", "-b", "main");
        Run("remote", "add", "origin", bare);
        Run("push", "-q", "-u", "origin", "main");
        return bare;
    }

    public RepoConfig Config(params string[] localBranches) => new() { Id = "r1", Path = Path, LocalBranches = [.. localBranches] };
}

public static class TestFolderExtensions
{
    /// <summary>A junction needs no special rights, a symbolic link does.</summary>
    public static async Task JunctionAsync(this TestFolder dir, string name, string target)
    {
        using var p = Process.Start(new ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", dir[name], target]) { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true })!;
        await p.WaitForExitAsync();
        Assert.Equal(0, p.ExitCode);
    }
}

/// <summary>The same rules as the index store: exact pair, or the newest merged verdict of a tip.</summary>
public sealed class MemoryCache : IMergeCache
{
    readonly ConcurrentDictionary<(string, string, string), (int Order, MergeVerdict Verdict)> _all = new();
    int _order;
    public int Count => _all.Count;
    public IEnumerable<string> Keys => _all.Keys.Select(k => k.Item1).Distinct();
    public MergeVerdict? Get(string key, string tip, string baseTip) => _all.TryGetValue((key, tip, baseTip), out var v) ? v.Verdict : null;
    public void Set(string key, string tip, string baseTip, MergeVerdict verdict) => _all[(key, tip, baseTip)] = (Interlocked.Increment(ref _order), verdict);
    public MergeVerdict? GetMergedBefore(string key, string tip) => _all.Where(a => a.Key.Item1 == key && a.Key.Item2 == tip
        && a.Value.Verdict.State is MergeState.Merged or MergeState.MergedByRebase or MergeState.MergedBySquash or MergeState.MergedEarlier).OrderByDescending(a => a.Value.Order).Select(a => a.Value.Verdict).FirstOrDefault();
    public (string BaseTip, MergeVerdict Verdict)? GetOpenBefore(string key, string tip) => _all.Where(a => a.Key.Item1 == key && a.Key.Item2 == tip && a.Value.Verdict is { State: MergeState.NotMerged, Basis: not null })
        .OrderByDescending(a => a.Value.Order).Select(a => ((string, MergeVerdict)?)(a.Key.Item3, a.Value.Verdict)).FirstOrDefault();
    public void Prune(string key, IReadOnlyCollection<string> tips, IReadOnlyCollection<string> baseTips)
    {
        static bool Merged(MergeVerdict v) => v.State is MergeState.Merged or MergeState.MergedByRebase or MergeState.MergedBySquash or MergeState.MergedEarlier;
        foreach (var a in _all.Where(a => a.Key.Item1 == key).ToList())
            if (!tips.Contains(a.Key.Item2) || !baseTips.Contains(a.Key.Item3) && _all.Any(n => n.Key.Item1 == key && n.Key.Item2 == a.Key.Item2 && Merged(n.Value.Verdict) == Merged(a.Value.Verdict) && n.Value.Order > a.Value.Order))
                _all.TryRemove(a.Key, out _);
    }
}
