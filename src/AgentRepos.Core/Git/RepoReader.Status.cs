using System.Collections.Concurrent;
using AgentRepos.Core.Model;

namespace AgentRepos.Core.Git;

public sealed partial class RepoReader
{
    /// <summary>More files than this are counted, but their write time is not read.</summary>
    const int MaxDatedFiles = 2000;

    /// <summary>One git process per worktree in <paramref name="ids"/>. The other worktrees keep what is known.</summary>
    async Task<IReadOnlyList<WorktreeInfo>> ReadStatusAsync(IReadOnlyList<WorktreeInfo> trees, IReadOnlySet<string>? ids, ConcurrentQueue<string> problems, CancellationToken ct) =>
        await Task.WhenAll(trees.Select(async w =>
        {
            if (!w.Exists || ids is not null && !ids.Contains(w.Id)) return w;
            try { return w with { Work = await ReadWorkingStateAsync(w, trees, background: ids is null && trees.Count > 1, ct).ConfigureAwait(false) }; }
            catch (Exception x) when (x is not OperationCanceledException)
            {
                // Keep the old state: its time shows the age. "Clean" would be a lie.
                problems.Enqueue($"The status of {w.Path} cannot be read: {Explain(x).Error}");
                return w;
            }
        })).ConfigureAwait(false);

    async Task<WorkingState> ReadWorkingStateAsync(WorktreeInfo w, IReadOnlyList<WorktreeInfo> all, bool background, CancellationToken ct)
    {
        // "dirty" = report only a submodule that is on another commit. No process and no scan in the submodule.
        List<string> args = ["status", "--porcelain=v2", "-z", "--untracked-files=normal", "--ignore-submodules=dirty", "--find-renames"];
        var nested = NestedIn(w, all);
        if (nested.Count > 0) { args.Add("--"); args.Add("."); args.AddRange(nested.Select(n => ":(exclude,top,literal,icase)" + n)); }
        // With a split index each reader sets the write time of the shared part. Then git must run without the right to do that.
        var at = GitFiles.Find(w.Path, up: false);
        bool split = at is not null && Directory.EnumerateFiles(at.GitDir, "sharedindex.*").Any();
        if (split && !_git.CanProtect(at!.GitDir)) throw new IOException("The repository has a split index, and git would change its write time on this drive.");
        var text = await _git.ReadAsync(w.Path, args, background: background, lowIntegrity: split, ct: ct).ConfigureAwait(false);
        return ParseStatus(text, w.Path);
    }

    /// <summary>Other worktrees inside this one (for example .claude/worktrees/x), relative with '/'. Without the exclusion they are "untracked".</summary>
    static List<string> NestedIn(WorktreeInfo w, IReadOnlyList<WorktreeInfo> all)
    {
        var key = PathNorm.Key(w.Path);
        const int maxChars = 20_000; // Windows allows 32,767 for a command line
        int chars = 0;
        return all.Where(o => o.Id != w.Id && PathNorm.Key(o.Path) is var k && k != key && PathNorm.IsUnder(k, key)).Select(o => PathNorm.Native(o.Path)[(key.Length + 1)..].Replace('\\', '/'))
            .TakeWhile(p => (chars += p.Length + 40) < maxChars).ToList();
    }

    /// <summary>
    /// "1 XY sub mH mI mW hH hI path", "2 XY sub mH mI mW hH hI score path" and then the old path, "u XY sub m1 m2 m3 mW h1 h2 h3 path", "? path".
    /// X = index against HEAD, Y = files against index, '.' = no change.
    /// </summary>
    internal static WorkingState ParseStatus(string text, string root)
    {
        int staged = 0, modified = 0, deleted = 0, untracked = 0, conflicted = 0, total = 0;
        var files = new List<ChangedFile>(); DateTimeOffset? newest = null;
        var f = text.Split('\0');
        for (int i = 0; i < f.Length; i++)
        {
            var e = f[i];
            if (e.Length < 3 || e[1] != ' ') continue;
            char status; int skip;
            switch (e[0])
            {
                case '1' or '2' when e.Length > 4:
                    char x = e[2], y = e[3];
                    if (x != '.') staged++;
                    if (x == 'D' || y == 'D') deleted++; else if (y != '.') modified++;
                    status = y == 'D' || x == 'D' ? 'D' : x is 'A' or 'R' or 'C' ? x : y != '.' ? y : x;
                    skip = e[0] == '1' ? 8 : 9;
                    if (e[0] == '2') i++; // the old path is the next field. It can start with any character.
                    break;
                case 'u': conflicted++; status = 'U'; skip = 10; break;
                case '?': untracked++; status = '?'; skip = 1; break;
                default: continue;
            }
            int at = 0;
            while (skip > 0 && (at = e.IndexOf(' ', at) + 1) > 0) skip--;
            if (skip > 0) continue;
            var path = e[at..];
            var written = total++ < MaxDatedFiles && status != 'D' ? WriteTime(root, path) : null;
            if (written is not null && (newest is null || written > newest)) newest = written;
            if (files.Count < WorkingState.MaxFiles) files.Add(new(path, status, written));
        }
        return new() { Staged = staged, Modified = modified, Deleted = deleted, Untracked = untracked, Conflicted = conflicted, Total = total, Files = files, NewestChange = newest, ReadAt = DateTimeOffset.UtcNow };
    }

    /// <summary>git shows a new folder as one entry "folder/". Its own write time does not change when a file in it is edited.</summary>
    static DateTimeOffset? WriteTime(string root, string path)
    {
        try { return path.EndsWith('/') ? GitFiles.NewestWrite(Path.Combine(root, path)) : GitFiles.WriteTime(Path.Combine(root, path)); }
        catch (ArgumentException) { return null; }
    }
}
