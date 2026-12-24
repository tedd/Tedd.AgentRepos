using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using AgentRepos.Core.Model;

namespace AgentRepos.Core.Git;

/// <summary>
/// Submodules, and repositories that "git add ." put into the index of the one around them. For git status they are one entry with the id of a commit.
/// By default git starts a status process in each of them, but then their own configuration counts, which can start programs. So the app reads each of
/// them in the same protected way as a worktree. Costs nothing in a repository without them.
/// </summary>
public sealed partial class RepoReader
{
    /// <summary>One git process for the folder and one for each submodule that is checked out, also for those in a submodule.</summary>
    async Task<FolderState> ReadFolderAsync(Checkout c, CancellationToken ct)
    {
        var (work, gap, links) = await ReadFilesAsync(c, ct).ConfigureAwait(false);
        var paths = links.Where(l => GitFiles.IsCheckedOut(c.Folder, l)).ToList();
        if (paths.Count == 0) return new(work, gap, false, []);
        var hide = GitFiles.ReadIgnoreSettings(c.Folder, c.At.CommonDir);
        var modules = await Task.WhenAll(paths.Select(p => ReadModuleAsync(c, p, hide.GetValueOrDefault(p) ?? hide.GetValueOrDefault(""), ct))).ConfigureAwait(false);
        foreach (var m in modules) work = Join(work, m.Work);
        var gaps = modules.Select(m => m.Gap).Prepend(gap).OfType<string>().Take(3).ToList();
        return new(work, gaps.Count == 0 ? null : string.Join(" ", gaps), true, [.. modules.SelectMany(m => m.Modules)]);
    }

    /// <summary>The state of one submodule, with paths that are relative to the folder around it.</summary>
    async Task<FolderState> ReadModuleAsync(Checkout around, string path, string? hide, CancellationToken ct)
    {
        var folder = Path.Combine(around.Folder, path.Replace('/', '\\'));
        try
        {
            var at = GitFiles.Find(folder, up: false) ?? throw new IOException("Its .git file does not lead to a repository.");
            // A tool that copies a checkout also copies the .git file. Then git would tell about the files of the first folder.
            if (at.GitDir == at.CommonDir && PathNorm.Key(GitFiles.FinalPath(at.MainPath)) != PathNorm.Key(GitFiles.FinalPath(folder))) throw new IOException("Its .git file belongs to another folder.");
            var trees = GitFiles.ReadWorktrees(at);
            var others = trees.Where(t => t.Id.Length > 0 && t.Missing != WorktreeMissing.NoGitFile).Select(t => t.Path);
            var state = await ReadFolderAsync(new(at, folder, [.. around.Others, .. others], around.Main is null ? null : Path.Combine(around.Main, path), around.NoRemote, around.Background), ct).ConfigureAwait(false);
            var own = await ReadModuleWorkAsync(at, folder, trees, around, ct).ConfigureAwait(false);
            string In(string p) => path + "/" + p;
            var work = Hide(state.Work, hide);
            return new(work with { Files = [.. work.Files.Select(f => f with { Path = In(f.Path) })], Ignored = [.. work.Ignored.Select(In)], IgnoredFolders = [.. work.IgnoredFolders.Select(In)], Remark = work.Remark is null ? null : $"In {path}: {work.Remark}" },
                state.Gap is null ? null : $"In {path}: {state.Gap}", true, [.. own is null ? [] : new[] { own with { Path = path } }, .. state.Modules.Select(m => m with { Path = In(m.Path) })]);
        }
        catch (Exception x) when (x is not OperationCanceledException)
        {
            // The folder can be gone since the index was read. Else its files are not known, and "clean" would be a lie.
            return new(new(), GitFiles.IsCheckedOut(around.Folder, path) ? $"The repository in {path} cannot be read: {Explain(x).Error}" : null, true, []);
        }
    }

    static WorkingState Join(WorkingState a, WorkingState b) => a with
    {
        Staged = a.Staged + b.Staged, Modified = a.Modified + b.Modified, Deleted = a.Deleted + b.Deleted, Untracked = a.Untracked + b.Untracked, Conflicted = a.Conflicted + b.Conflicted, Total = a.Total + b.Total,
        Files = [.. a.Files.Concat(b.Files).Take(WorkingState.MaxFiles)], Ignored = [.. a.Ignored.Concat(b.Ignored).Take(WorkingState.MaxIgnored)], IgnoredTotal = a.IgnoredTotal + b.IgnoredTotal,
        IgnoredFolders = [.. a.IgnoredFolders.Concat(b.IgnoredFolders).Take(WorkingState.MaxIgnoredFolders)], Remark = a.Remark is null ? b.Remark : b.Remark is null ? a.Remark : a.Remark + " " + b.Remark,
        NewestChange = a.NewestChange is { } x && b.NewestChange is { } y ? (x > y ? x : y) : a.NewestChange ?? b.NewestChange
    };

    /// <summary>
    /// Some projects write into their submodules with each build, and their setting "ignore" stops git from telling it. Then such a change is no news here,
    /// but the removal of the worktree still deletes it. So it goes to the ignored files.
    /// </summary>
    static WorkingState Hide(WorkingState w, string? setting)
    {
        bool all = setting is "dirty" or "all";
        if (!all && setting != "untracked" || !w.IsDirty) return w;
        var kept = w.Files.Where(f => !all && f.Status != '?').ToList(); int hidden = all ? w.Total : w.Untracked;
        return new()
        {
            Staged = all ? 0 : w.Staged, Modified = all ? 0 : w.Modified, Deleted = all ? 0 : w.Deleted, Conflicted = all ? 0 : w.Conflicted, Total = w.Total - hidden, Files = kept,
            NewestChange = kept.Max(f => f.WrittenAt), Ignored = [.. w.Files.Except(kept).Select(f => f.Path).Concat(w.Ignored).Take(WorkingState.MaxIgnored)], IgnoredTotal = w.IgnoredTotal + hidden, IgnoredFolders = w.IgnoredFolders, Remark = all ? null : w.Remark, ReadAt = w.ReadAt
        };
    }

    // ---------- commits ----------

    /// <summary>The answer of <see cref="ReadModuleCommitsAsync"/> for this state of the refs, by git folder.</summary>
    readonly ConcurrentDictionary<string, (string Key, List<string> Commits)> _moduleCommits = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Commits and stashes that no remote has. "git submodule update" also takes commits that no remote branch has, for example from a pull request, and it
    /// can cut the history. So the log is the proof: only commits that were made here count, and without such a line there is no question to git.
    /// </summary>
    async Task<ModuleWork?> ReadModuleWorkAsync(GitLayout at, string folder, List<WorktreeFiles> trees, Checkout around, CancellationToken ct)
    {
        // A worktree of a repository that is somewhere else: that one keeps the commits
        if (at.GitDir != at.CommonDir) return null;
        // Without any remote there is nothing to push, and only the removal of a worktree destroys the commits
        if (around.NoRemote && GitFiles.RemoteUrl(at.CommonDir, out _) is null) return null;
        var log = GitFiles.ReadReflog(Path.Combine(at.CommonDir, "logs", "HEAD"));
        var logs = new RepoLogs(at.CommonDir); logs.OfHead(log, detached: true, _ => true);
        var own = log.Where(e => logs.Made.Contains(e.NewOid)).DistinctBy(e => e.NewOid).ToList();
        var stashes = GitFiles.ReadReflog(GitFiles.LogOf(at.CommonDir, "refs/stash"));
        // gc removes old lines, the reftable format has no such file, and each worktree of the submodule has a log of its own
        bool complete = log.Count > 0 && GitFiles.IsZero(log[0].OldOid) && trees.Count <= 1;
        var commits = own.Count == 0 && complete ? [] : await ReadModuleCommitsAsync(at, folder, trees.FirstOrDefault(t => t.Id.Length == 0)?.HeadOid, own, complete, around.Background, ct).ConfigureAwait(false);
        if (commits.Count == 0 && stashes.Count == 0) return null;
        var last = own.LastOrDefault(e => commits.Contains(e.NewOid))?.At ?? (commits.Count > 0 ? log.LastOrDefault()?.At : null);
        return stashes.Count > 0 && !(last > stashes[^1].At) ? new("", stashes[^1].NewOid, commits.Count, stashes.Count, stashes[^1].At) : new("", commits[0], commits.Count, stashes.Count, last);
    }

    /// <summary>Newest first. One git process when a ref moved since the last call.</summary>
    async Task<List<string>> ReadModuleCommitsAsync(GitLayout at, string folder, string? head, List<ReflogEntry> own, bool complete, bool background, CancellationToken ct)
    {
        const int max = 1000;
        // The refs of the reftable format are in a binary table. Its list changes with each of them.
        var refs = at.IsReftable ? GitFiles.WriteTime(Path.Combine(at.CommonDir, "reftable", "tables.list"))?.UtcTicks.ToString(CultureInfo.InvariantCulture)
            : string.Join('\n', GitFiles.ReadRefs(at.CommonDir, "refs/").OrderBy(r => r.Key, StringComparer.Ordinal).Select(r => r.Key + " " + r.Value));
        var key = Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes($"{head}\n{complete}\n{own.LastOrDefault()?.NewOid}\n{refs}".AsSpan())));
        if (_moduleCommits.TryGetValue(at.CommonDir, out var known) && known.Key == key) return known.Commits;
        List<string> args = ["rev-list", "--max-count=" + max, "--branches"];
        if (at.IsReftable) args.Add("--glob=refs/stash");
        bool detached = head is not null && own.Count > 0; // without an own commit, others made what a detached HEAD is on
        if (detached) args.Add(head!);
        args.AddRange(["--not", "--remotes", "--"]);
        var r = await _git.RunAsync(folder, args, env: PlaceOf(at, folder), background: background, ct: ct).ConfigureAwait(false);
        if (!r.Ok) throw GitFailedException.Of(args, r);
        var open = r.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
        var made = own.Select(e => e.NewOid).ToHashSet(StringComparer.Ordinal);
        var mine = open.Where(made.Contains).ToList();
        // The line of the commit is gone. A local branch is a sign of own work too, but not when the history is cut.
        if (mine.Count == 0 && !complete && !detached && !File.Exists(Path.Combine(at.CommonDir, "shallow"))) mine = open;
        _moduleCommits[at.CommonDir] = (key, mine);
        return mine;
    }
}
