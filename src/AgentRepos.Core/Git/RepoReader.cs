using System.Collections.Concurrent;
using AgentRepos.Core.Model;

namespace AgentRepos.Core.Git;

/// <summary>
/// Reads repositories with few git processes: one for all refs, two more when a ref moved, and one status per worktree.
/// Worktrees, reflogs and stashes come directly from the files.
/// </summary>
public sealed partial class RepoReader : IRepoReader
{
    readonly GitRunner _git;
    readonly MergeDetector _detector;
    readonly string _scratch;

    /// <param name="scratchFolder">A folder of the app. The merge test writes temporary git objects there, and never into a repository.</param>
    public RepoReader(string scratchFolder) : this(scratchFolder, new GitRunner()) { }

    internal RepoReader(string scratchFolder, GitRunner git) => (_git, _detector, _scratch) = (git, new MergeDetector(git, scratchFolder), scratchFolder);

    // Task.Run: starting a process blocks for some milliseconds, and the caller can be the UI thread.

    public Task<RepoIdentity> IdentifyAsync(string path, CancellationToken ct) => Task.Run(() => IdentifyCoreAsync(path, ct), ct);

    async Task<RepoIdentity> IdentifyCoreAsync(string path, CancellationToken ct)
    {
        static RepoIdentity No(RepoState state, string error) => new(state, "", "", null, null, [], error);
        var folder = PathNorm.Native(path);
        if (folder.Length == 0) return No(RepoState.NotAGitRepository, "This is not a full path.");
        if (!Directory.Exists(folder)) return No(RepoState.Missing, NoFolder);
        if (GitFiles.Find(folder, up: true) is not { } at) return No(RepoState.NotAGitRepository, NoRepository);
        var common = GitFiles.FinalPath(at.CommonDir);
        var main = GitFiles.FinalPath(at.MainPath);
        try
        {
            var refs = await ReadRefsAsync(at, ct).ConfigureAwait(false);
            var (auto, _) = AutomaticLocalBranch(refs, null, await MainBranchAsync(at, ct).ConfigureAwait(false));
            return new(RepoState.Ok, main, common, await RemoteUrlAsync(at, ct).ConfigureAwait(false), auto, refs.Branches.Select(b => b.Name).ToList(), null);
        }
        catch (Exception x) when (x is not OperationCanceledException)
        {
            var (state, error) = Explain(x);
            if (state != RepoState.DubiousOwnership) return new(state, main, common, null, null, [], error);
            var refs = RefsFromFiles(at);
            var (auto, _) = AutomaticLocalBranch(refs, null, GitFiles.ReadWorktrees(at).FirstOrDefault(w => w.Id.Length == 0)?.Branch);
            return new(state, main, common, GitFiles.RemoteUrl(at.CommonDir, out _), auto, refs.Branches.Select(b => b.Name).ToList(), error);
        }
    }

    public Task<RepoSnapshot> ReadAsync(RepoConfig repo, RepoSnapshot? previous, RefreshScope scope, IMergeCache cache, CancellationToken ct) =>
        Task.Run(() => ReadCoreAsync(repo, previous, scope, cache, ct), ct);

    async Task<RepoSnapshot> ReadCoreAsync(RepoConfig repo, RepoSnapshot? previous, RefreshScope scope, IMergeCache cache, CancellationToken ct)
    {
        var path = PathNorm.Native(repo.Path);
        RepoSnapshot No(RepoState state, string error) => new() { RepoId = repo.Id, Path = path.Length > 0 ? path : repo.Path, State = state, Error = error, ScannedAt = DateTimeOffset.UtcNow };
        if (previous?.RepoId != repo.Id) previous = null;
        try
        {
            if (path.Length == 0) return No(RepoState.NotAGitRepository, "This is not a full path.");
            if (!Directory.Exists(path)) return No(RepoState.Missing, NoFolder);
            // Not further up: a folder that lost its .git must not show the repository around it
            if (GitFiles.Find(path, up: false) is not { } at) return No(RepoState.NotAGitRepository, NoRepository);
            var common = GitFiles.FinalPath(at.CommonDir);
            if (previous is not null && PathNorm.Key(previous.CommonDir) != PathNorm.Key(common)) previous = null;

            var parts = scope.Parts;
            if (previous is not { State: RepoState.Ok }) parts |= RefreshParts.Refs | RefreshParts.Worktrees | RefreshParts.Stashes;
            var snapshot = (previous ?? No(RepoState.Ok, "")) with { Path = at.MainPath, CommonDir = common, State = RepoState.Ok, Error = null, ScannedAt = DateTimeOffset.UtcNow };
            try
            {
                var problems = new ConcurrentQueue<string>();
                if ((parts & (RefreshParts.Refs | RefreshParts.Worktrees)) != 0) snapshot = await ReadStructureAsync(repo, snapshot, at, parts.HasFlag(RefreshParts.Refs), cache, ct).ConfigureAwait(false);
                var stashes = parts.HasFlag(RefreshParts.Stashes) ? ReadStashesAsync(at, ct) : null;
                if (parts.HasFlag(RefreshParts.Status)) snapshot = snapshot with { Worktrees = await ReadStatusAsync(at, snapshot.Worktrees, scope.WorktreeIds, problems, ct).ConfigureAwait(false) };
                if (stashes is not null) snapshot = snapshot with { Stashes = await stashes.ConfigureAwait(false) };
                return problems.IsEmpty ? snapshot : snapshot with { Error = string.Join("\n", problems.Distinct().Take(3)) };
            }
            catch (GitFailedException x) when (x.IsDubiousOwnership) { return ReadFromFiles(repo, snapshot, at, Explain(x).Error); }
        }
        catch (Exception x) when (x is not OperationCanceledException)
        {
            var (state, error) = Explain(x);
            // The data of the last scan stays: a timeout must not look like a deletion of all branches
            return state == RepoState.Error && previous is not null ? previous with { State = state, Error = error, ScannedAt = DateTimeOffset.UtcNow } : No(state, error);
        }
    }

    const string NoFolder = "The folder does not exist.", NoRepository = "There is no git repository in this folder.";

    static (RepoState State, string Error) Explain(Exception x) => x switch
    {
        GitFailedException { IsDubiousOwnership: true } => (RepoState.DubiousOwnership, "The folder belongs to another Windows account, so git refuses to read it (dubious ownership). Only facts from the files are shown."),
        GitFailedException { IsNotARepository: true } => (RepoState.NotAGitRepository, NoRepository),
        GitFailedException g when g.Message.Contains("unknown field name", StringComparison.Ordinal) => (RepoState.Error, "This version of git is too old. Version 2.41 or newer is needed."),
        _ => (RepoState.Error, x.Message)
    };

    /// <summary>git runs in the main checkout. A bare repository has none.</summary>
    static string WorkDir(GitLayout at) => at.IsBare ? at.CommonDir : at.MainPath;

    async Task<string?> RemoteUrlAsync(GitLayout at, CancellationToken ct)
    {
        var url = GitFiles.RemoteUrl(at.CommonDir, out var incomplete);
        if (!incomplete) return url;
        var r = await _git.RunAsync(WorkDir(at), ["config", "--get", "remote.origin.url"], ct: ct).ConfigureAwait(false);
        return r.Ok && r.Out.Trim() is { Length: > 0 } u ? GitFiles.WithoutSecrets(u) : null;
    }

    /// <summary>
    /// A fetch in a linked worktree writes FETCH_HEAD in its admin folder. A new clone has none, but a line in its log.
    /// A fetch that fails leaves an empty file, and then the time of the last scan is still right.
    /// </summary>
    static DateTimeOffset? LastFetch(GitLayout at, IEnumerable<WorktreeFiles> trees, DateTimeOffset? known)
    {
        var files = trees.Select(w => w.Dir).Append(at.CommonDir).Distinct().Select(d => new FileInfo(Path.Combine(d, "FETCH_HEAD"))).Where(f => f is { Exists: true, Length: > 0 });
        var clone = GitFiles.ReadReflog(Path.Combine(at.CommonDir, "logs", "HEAD"), firstOnly: true) is [{ Message: var m, At: var t }] && m.StartsWith("clone:", StringComparison.Ordinal) ? t : (DateTimeOffset?)null;
        return files.Select(f => (DateTimeOffset?)new DateTimeOffset(f.LastWriteTimeUtc, TimeSpan.Zero)).Append(clone).Append(known).Max();
    }

    // ---------- worktrees and stashes ----------

    /// <summary>Worktrees with branch and HEAD. The reftable format keeps HEAD in a binary table, so that git must answer.</summary>
    async Task<List<WorktreeFiles>> ReadWorktreesAsync(GitLayout at, CancellationToken ct)
    {
        var list = GitFiles.ReadWorktrees(at);
        if (!at.IsReftable) return list;
        var heads = new Dictionary<string, (string? Branch, string? Head)>();
        // Fields end with NUL and records with one more
        foreach (var record in (await _git.ReadAsync(WorkDir(at), ["worktree", "list", "--porcelain", "-z"], ct: ct).ConfigureAwait(false)).Split("\0\0", StringSplitOptions.RemoveEmptyEntries))
        {
            string path = ""; string? head = null, branch = null;
            foreach (var f in record.Split('\0'))
                if (f.StartsWith("worktree ", StringComparison.Ordinal)) path = f[9..];
                else if (f.StartsWith("HEAD ", StringComparison.Ordinal)) head = f[5..];
                else if (f.StartsWith("branch refs/heads/", StringComparison.Ordinal)) branch = f[18..];
            heads[PathNorm.Key(path)] = (branch, branch is null && head is not null && !GitFiles.IsZero(head) ? head : null);
        }
        return list.Select(w => heads.TryGetValue(PathNorm.Key(w.Path), out var h) ? w with { Branch = h.Branch, HeadOid = h.Head } : w).ToList();
    }

    async Task<string?> MainBranchAsync(GitLayout at, CancellationToken ct) => (await ReadWorktreesAsync(at, ct).ConfigureAwait(false)).FirstOrDefault(w => w.Id.Length == 0)?.Branch;

    /// <summary>The reflog of refs/stash is the stash list, newest last.</summary>
    async Task<IReadOnlyList<StashInfo>> ReadStashesAsync(GitLayout at, CancellationToken ct)
    {
        if (!at.IsReftable) return GitFiles.ReadReflog(Path.Combine(at.CommonDir, "logs", "refs", "stash")).AsEnumerable().Reverse().Select((e, i) => Stash(i, e.NewOid, e.At, e.Message)).ToList();
        var r = await _git.RunAsync(WorkDir(at), ["log", "-g", "-z", "--format=%H%x00%ct%x00%gs", "refs/stash", "--"], ct: ct).ConfigureAwait(false);
        if (!r.Ok) return []; // no stash
        var f = r.Out.Split('\0');
        return Enumerable.Range(0, f.Length / 3).Select(i => Stash(i, f[3 * i], GitFiles.Unix(f[3 * i + 1]) ?? default, f[3 * i + 2])).ToList();
    }

    /// <summary>"WIP on main: 1a2b3c4 subject", "On main: text", or "WIP on (no branch): ..." for a detached HEAD.</summary>
    static StashInfo Stash(int index, string oid, DateTimeOffset at, string message)
    {
        int start = message.StartsWith("WIP on ", StringComparison.Ordinal) ? 7 : message.StartsWith("On ", StringComparison.Ordinal) ? 3 : -1;
        int colon = start < 0 ? -1 : message.IndexOf(": ", start, StringComparison.Ordinal);
        var branch = colon < 0 ? null : message[start..colon];
        return new(index, oid, at, message, branch == "(no branch)" ? null : branch);
    }

    // ---------- commits ----------

    // Trailer keys are compared without case. %x1f separates several values.
    const string CommitFormat = "--format=%H%x00%P%x00%at%x00%ct%x00%an%x00%ae%x00%s%x00%(trailers:key=Co-Authored-By,valueonly,unfold,separator=%x1f)";
    const int CommitFields = 8;
    /// <summary>Protects the memory when a branch has no common history with the local branches.</summary>
    const int MaxOpenCommits = 20_000;

    public Task<IReadOnlyList<CommitInfo>> ReadCommitsAsync(RepoSnapshot snapshot, string tip, int max, CancellationToken ct) =>
        ReadLogAsync(snapshot, [tip], ["--max-count=" + max], ct);

    public Task<IReadOnlyList<CommitInfo>> ReadOpenCommitsAsync(RepoSnapshot snapshot, CancellationToken ct) =>
        ReadLogAsync(snapshot, snapshot.Worktrees.Where(w => w.Branch is null && w.Head.Length > 0).Select(w => w.Head), ["--max-count=" + MaxOpenCommits, "--branches"], ct);

    Task<IReadOnlyList<CommitInfo>> ReadLogAsync(RepoSnapshot snapshot, IEnumerable<string> tips, IReadOnlyList<string> options, CancellationToken ct) => Task.Run<IReadOnlyList<CommitInfo>>(async () =>
    {
        if (snapshot.State != RepoState.Ok || GitFiles.Find(snapshot.Path, up: false) is not { } at) return [];
        // --ignore-missing: only one of refs/heads/X and refs/remotes/origin/X can exist, and a lost HEAD must not hide the others
        var o = await _git.ReadAsync(WorkDir(at), ["log", "-z", "--ignore-missing", "--stdin", CommitFormat, .. options, "--not", .. snapshot.LocalBranches.SelectMany(RefsOf), "--"],
            string.Concat(tips.Distinct().Select(t => t + "\n")), ct: ct).ConfigureAwait(false);
        var f = o.Split('\0');
        var list = new List<CommitInfo>(f.Length / CommitFields);
        for (int i = 0; i + CommitFields <= f.Length; i += CommitFields)
            list.Add(new(f[i], f[i + 1].Split(' ', StringSplitOptions.RemoveEmptyEntries), GitFiles.Unix(f[i + 2]) ?? default, GitFiles.Unix(f[i + 3]) ?? default, f[i + 4], f[i + 5], f[i + 6],
                f[i + 7].Length == 0 ? null : f[i + 7].Replace("\x1f", "; ")));
        return list;
    }, ct);

    static string[] RefsOf(string branch) => ["refs/heads/" + branch, "refs/remotes/origin/" + branch];

    /// <summary>Which of the noise folder names hold tracked files in this repository (for example "bin" with scripts in it).</summary>
    public Task<IReadOnlyList<string>> FindTrackedNoiseAsync(string path, IReadOnlyList<string> names, CancellationToken ct) => Task.Run<IReadOnlyList<string>>(async () =>
    {
        if (names.Count == 0 || GitFiles.Find(PathNorm.Native(path), up: false) is not { IsBare: false }) return [];
        var r = await _git.RunAsync(PathNorm.Native(path), ["ls-files", "-z", "--", .. names.Select(n => ":(top,icase,glob)**/" + n + "/**")], ct: ct).ConfigureAwait(false);
        if (!r.Ok) return [];
        var set = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in r.Out.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            foreach (var part in file.Split('/')[..^1])
                if (set.TryGetValue(part, out var name)) found.Add(name);
        return names.Where(found.Contains).ToList();
    }, ct);
}
