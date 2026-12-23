using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace AgentRepos.Core.Git;

public sealed record GitResult(int ExitCode, string Out, string Err)
{
    public bool Ok => ExitCode == 0;
}

/// <summary>git.exe is not installed, or it cannot be started.</summary>
public sealed class GitMissingException(string message) : Exception(message);

/// <summary>git ended with an error. The message is git's own text.</summary>
public sealed class GitFailedException(int exitCode, string message) : Exception(message)
{
    public int ExitCode => exitCode;
    internal static GitFailedException Of(IReadOnlyList<string> args, GitResult r) => new(r.ExitCode, r.Err.Trim() is { Length: > 0 } e ? e : $"git {args[0]} ended with code {r.ExitCode}.");
    /// <summary>The folder belongs to another Windows account, so git refuses to read it.</summary>
    public bool IsDubiousOwnership => Message.Contains("dubious ownership", StringComparison.Ordinal);
    public bool IsNotARepository => Message.Contains("not a git repository", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Starts git processes that only read. All instances share one limit, because the cost of a call is mostly the start
/// of the process (60 to 80 ms of CPU time).
/// </summary>
public sealed class GitRunner
{
    public const int MaxProcesses = 8;
    /// <summary>Background work leaves room for a refresh that the user waits for.</summary>
    public const int MaxBackground = 6;
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(2);

    static readonly SemaphoreSlim Slots = new(MaxProcesses), BackgroundSlots = new(MaxBackground);
    static readonly Encoding Utf8 = new UTF8Encoding(false);
    // These say where the user's own configuration is. Every other GIT_* variable can redirect or change a call.
    static readonly string[] Keep = ["GIT_CONFIG_GLOBAL", "GIT_CONFIG_SYSTEM", "GIT_CONFIG_NOSYSTEM"];
    static string? s_located;

    readonly bool _fixed;
    readonly string? _exe;
    readonly IReadOnlyDictionary<string, string>? _env;

    public GitRunner() { }

    /// <summary>For tests: a fixed program (null = git is not installed) and extra environment variables.</summary>
    internal GitRunner(string? exe, IReadOnlyDictionary<string, string>? env = null) => (_fixed, _exe, _env) = (true, exe, env);

    /// <summary>The real git.exe, or null. The search ends with the first success.</summary>
    public string? GitExe => _fixed ? _exe : s_located ??= Locate();

    /// <summary>For tests: called with the arguments of each process.</summary>
    internal Action<IReadOnlyList<string>>? Started { get; set; }

    /// <summary>For tests: factor for all time limits, because a computer that runs many tests can be very slow.</summary>
    internal int Patience { get; set; } = 1;

    /// <summary>Does low integrity stop writes in this folder? Tests replace it, because they have no such drive.</summary>
    internal Func<string, bool> CanProtect { get; set; } = LowIntegrityProcess.Protects;

    /// <summary>"Git\cmd\git.exe" and "Git\bin\git.exe" are 45 KB launchers that start the real program as a second process.</summary>
    internal static string? Locate()
    {
        var dirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries).Select(d => d.Trim().Trim('"'));
        string Known(Environment.SpecialFolder f, string sub) => Path.Combine(Environment.GetFolderPath(f), sub, "cmd");
        foreach (var dir in dirs.Append(Known(Environment.SpecialFolder.ProgramFiles, "Git")).Append(Known(Environment.SpecialFolder.LocalApplicationData, @"Programs\Git")))
        {
            // A relative entry would find a git.exe inside of a repository
            if (!Path.IsPathFullyQualified(dir)) continue;
            var exe = Path.Combine(dir, "git.exe");
            if (!File.Exists(exe)) continue;
            if (Path.GetDirectoryName(Path.GetDirectoryName(exe)) is { } root) // ...\Git from ...\Git\cmd\git.exe
                foreach (var sub in (ReadOnlySpan<string>)["ucrt64", "mingw64", "clangarm64"])
                    if (Path.Combine(root, sub, "bin", "git.exe") is var real && File.Exists(real)) return real;
            return exe;
        }
        return null;
    }

    /// <summary>As <see cref="RunAsync"/>, but an exit code other than 0 throws <see cref="GitFailedException"/>.</summary>
    public async Task<string> ReadAsync(string workDir, IReadOnlyList<string> args, string? stdin = null, bool background = false, bool lowIntegrity = false, CancellationToken ct = default)
    {
        var r = await RunAsync(workDir, args, stdin, null, background, lowIntegrity: lowIntegrity, ct: ct).ConfigureAwait(false);
        return r.Ok ? r.Out : throw GitFailedException.Of(args, r);
    }

    /// <param name="background">Lower priority and a smaller share of the processes.</param>
    /// <param name="timeout">Counts from the start of the process, not from the start of the wait for a free slot.</param>
    /// <param name="lowIntegrity">
    /// For commands that would write: Windows refuses each write outside of the folders from <see cref="LowIntegrityProcess.CreateWritableFolder"/>.
    /// </param>
    /// <exception cref="TimeoutException">The process was stopped.</exception>
    public async Task<GitResult> RunAsync(string workDir, IReadOnlyList<string> args, string? stdin = null, IReadOnlyDictionary<string, string>? env = null,
        bool background = false, TimeSpan? timeout = null, bool lowIntegrity = false, CancellationToken ct = default)
    {
        var exe = GitExe ?? throw new GitMissingException("Git is not installed, or git.exe is not on the PATH.");
        if (background) await BackgroundSlots.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await Slots.WaitAsync(ct).ConfigureAwait(false);
            try { return await RunOneAsync(exe, workDir, args, stdin, env, background, (timeout ?? DefaultTimeout) * Patience, lowIntegrity, ct).ConfigureAwait(false); }
            finally { Slots.Release(); }
        }
        finally { if (background) BackgroundSlots.Release(); }
    }

    async Task<GitResult> RunOneAsync(string exe, string workDir, IReadOnlyList<string> args, string? stdin, IReadOnlyDictionary<string, string>? env, bool background, TimeSpan timeout, bool lowIntegrity, CancellationToken ct)
    {
        // Process.Start gives the same error for a missing folder and a missing program
        if (!Directory.Exists(workDir)) throw new DirectoryNotFoundException("The folder does not exist: " + workDir);
        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = workDir, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            RedirectStandardInput = true, StandardOutputEncoding = Utf8, StandardErrorEncoding = Utf8, StandardInputEncoding = Utf8,
        };
        foreach (var a in (ReadOnlySpan<string>)[
            "--no-optional-locks",               // status must not rewrite .git/index (it would also trigger our own watcher)
            "-c", "core.fsmonitor=false",        // never start git's fsmonitor daemon
            "-c", "core.quotepath=false",
            "-c", "core.longpaths=true",         // else git leaves out folders with a path of more than 260 characters
            "-c", "i18n.logOutputEncoding=UTF-8",
            "-c", "log.showSignature=false"])    // would start gpg
            psi.ArgumentList.Add(a);
        foreach (var a in args) psi.ArgumentList.Add(a);

        var e = psi.Environment;
        foreach (var k in e.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase) && !Keep.Contains(k, StringComparer.OrdinalIgnoreCase)).ToList()) e.Remove(k);
        e["GIT_OPTIONAL_LOCKS"] = "0";           // also for processes that git starts
        e["GIT_TERMINAL_PROMPT"] = "0";
        e["GIT_NO_LAZY_FETCH"] = "1";            // partial clones: fail instead of downloading missing objects
        e["LC_ALL"] = "C";
        // Each call starts in the root of a repository. When that one is damaged, git must not take a repository further up.
        if (Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(workDir)) is { } parent) e["GIT_CEILING_DIRECTORIES"] = parent;
        if (_env is not null) foreach (var (k, v) in _env) e[k] = v;
        if (env is not null) foreach (var (k, v) in env) e[k] = v;

        Started?.Invoke(args);
        LowIntegrityProcess.Child child;
        try
        {
            if (lowIntegrity) child = LowIntegrityProcess.Start(psi, background);
            else { var started = Process.Start(psi) ?? throw new GitMissingException("Git did not start."); child = new(started, started.StandardInput, started.StandardOutput, started.StandardError); }
        }
        catch (Win32Exception x) { throw new GitMissingException("Git cannot be started: " + x.Message); }
        var p = child.Process;
        using var input = child.In; using var output = child.Out; using var errors = child.Err; using var _ = p;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stop.CancelAfter(timeout);
        await using var kill = stop.Token.UnsafeRegister(static o => Kill((Process)o!), p);
        if (background) try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch (Exception x) when (x is InvalidOperationException or Win32Exception) { } // it has already ended
        var o = output.ReadToEndAsync(CancellationToken.None);
        var r = errors.ReadToEndAsync(CancellationToken.None);
        try
        {
            if (stdin is not null) await input.WriteAsync(stdin.AsMemory(), stop.Token).ConfigureAwait(false);
            input.Close();
        }
        catch (IOException) { } // git ended before it read all of its input: the exit code tells the reason
        catch (OperationCanceledException) { }
        try
        {
            var texts = await Task.WhenAll(o, r).WaitAsync(stop.Token).ConfigureAwait(false);
            await p.WaitForExitAsync(stop.Token).ConfigureAwait(false);
            return new(p.ExitCode, texts[0], texts[1]);
        }
        catch (OperationCanceledException)
        {
            Kill(p);
            // Keep the slot until the process is gone. The limit is for a process that Windows cannot end.
            try { await p.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false); } catch (TimeoutException) { }
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException($"git {args[0]} did not finish in {timeout.TotalSeconds:0} seconds.");
        }
    }

    static void Kill(Process p)
    {
        try { p.Kill(entireProcessTree: true); }
        catch (Exception x) when (x is InvalidOperationException or Win32Exception or AggregateException or NotSupportedException) { }
    }
}
