using System.Collections.Concurrent;
using System.Globalization;
using AgentRepos.Core.Model;

namespace AgentRepos.Core.Git;

public sealed partial class RepoReader
{
    /// <summary>More files than this are counted, but their write time is not read.</summary>
    const int MaxDatedFiles = 2000;
    /// <summary>So many ignored folders are searched for something that is not build output. The others count without a look.</summary>
    const int MaxSearchedFolders = 100;
    const int MaxComparedFiles = 200;

    /// <summary>One git process per worktree in <paramref name="ids"/>. The other worktrees keep what is known.</summary>
    async Task<IReadOnlyList<WorktreeInfo>> ReadStatusAsync(GitLayout repo, IReadOnlyList<WorktreeInfo> trees, IReadOnlySet<string>? ids, ConcurrentQueue<string> problems, CancellationToken ct) =>
        await Task.WhenAll(trees.Select(async w =>
        {
            if (!w.Exists || ids is not null && !ids.Contains(w.Id)) return w;
            try
            {
                var (work, gap) = await ReadWorkingStateAsync(w, trees, background: ids is null && trees.Count > 1, ct).ConfigureAwait(false);
                if (gap is not null) problems.Enqueue($"The status of {w.Path} is not complete. {gap}");
                return w with { Work = work, StatusError = gap, HasSubmodules = GitFiles.HasSubmodules(w.Path) };
            }
            catch (Exception x) when (x is not OperationCanceledException)
            {
                // The folder can be gone since the list of the worktrees was read
                if (GitFiles.MissingReason(w.Path, repo.CommonDir) is not WorktreeMissing.None and var missing) return w with { Exists = false, Missing = missing, Work = null, StatusError = null };
                // Keep the old state: its time shows the age. "Clean" would be a lie.
                var reason = Explain(x).Error;
                problems.Enqueue($"The status of {w.Path} cannot be read: {reason}");
                return w with { StatusError = reason };
            }
        })).ConfigureAwait(false);

    /// <returns>Gap: why the answer is not complete. For example, git only warns about folders that it could not open.</returns>
    async Task<(WorkingState Work, string? Gap)> ReadWorkingStateAsync(WorktreeInfo w, IReadOnlyList<WorktreeInfo> all, bool background, CancellationToken ct)
    {
        var at = GitFiles.Find(w.Path, up: false) ?? throw new IOException("The .git file in the folder does not lead to a repository.");
        if (!w.IsMain && !Path.GetFileName(at.GitDir).Equals(w.Id, StringComparison.OrdinalIgnoreCase)) throw new IOException("The folder belongs to another repository or worktree now.");
        // "dirty" = report only a submodule that is on another commit. No process and no scan in the submodule.
        // "matching" = an ignored folder is one entry, and git does not look into it.
        List<string> args = ["status", "--porcelain=v2", "-z", "--untracked-files=normal", "--ignored=matching", "--ignore-submodules=dirty", "--find-renames"];
        var nested = NestedIn(w, all);
        if (nested.Count > 0) { args.Add("--"); args.Add("."); args.AddRange(nested.Select(n => ":(exclude,top,literal,icase)" + n)); }
        // With a split index each reader sets the write time of the shared part. Then git must run without the right to do that.
        bool split = Directory.EnumerateFiles(at.GitDir, "sharedindex.*").Any();
        if (split && !_git.CanProtect(at.GitDir)) throw new IOException("The repository has a split index, and git would change its write time on this drive.");
        var env = new Dictionary<string, string>();
        if (at.NeedsGitDir) (env["GIT_DIR"], env["GIT_WORK_TREE"]) = (at.GitDir, w.Path);
        // git-lfs copies a changed file into its storage each time that it is asked for the state
        var lfs = Path.Combine(_scratch, "lfs-" + Guid.NewGuid().ToString("N")[..12]);
        List<(string Key, string Value)> config = [("lfs.storage", lfs.Replace('\\', '/')), ("core.filemode", "false")];
        var filters = await ForeignFiltersAsync(at, w.Path, env, ct).ConfigureAwait(false);
        foreach (var f in filters) config.AddRange([($"filter.{f}.clean", ""), ($"filter.{f}.process", ""), ($"filter.{f}.required", "false")]);
        // Not with "-c": the name of a filter can have a "="
        env["GIT_CONFIG_COUNT"] = config.Count.ToString(CultureInfo.InvariantCulture);
        for (int i = 0; i < config.Count; i++) (env["GIT_CONFIG_KEY_" + i], env["GIT_CONFIG_VALUE_" + i]) = config[i];
        try
        {
            var r = await _git.RunAsync(w.Path, args, env: env, background: background, lowIntegrity: split, ct: ct).ConfigureAwait(false);
            if (!r.Ok) throw GitFailedException.Of(args, r);
            var edited = new List<string>();
            var work = AddUnchecked(ParseStatus(r.Out, w.Path, nested, w.IsMain ? null : all.FirstOrDefault(m => m is { IsMain: true, Exists: true })?.Path, edited), w, at.GitDir);
            if (split) work = work with { IgnoredFolders = [] }; // tracked files can be in the other part of the index
            if (filters.Count > 0 && edited.Count > 0)
            {
                // Without the filter git compares the text of the file with the text that the filter made from it
                var a = await _git.RunAsync(w.Path, ["check-attr", "-z", "--stdin", "filter"], string.Join('\0', edited) + '\0', env, background, lowIntegrity: split, ct: ct).ConfigureAwait(false);
                if (!a.Ok) throw GitFailedException.Of(["check-attr"], a);
                int unsure = a.Out.Split('\0').Chunk(3).Count(f => f.Length == 3 && filters.Contains(f[2])); // path NUL "filter" NUL name NUL
                if (unsure > 0) work = work with { Remark = $"The repository names its own filter programs. AgentRepos does not start them, so {(unsure == 1 ? "1 file" : unsure.ToString("N0", CultureInfo.InvariantCulture) + " files")} can be in the list without a change." };
            }
            return (work, GapIn(r.Err));
        }
        finally { if (Directory.Exists(lfs)) MergeDetector.Delete(lfs); }
    }

    readonly ConcurrentDictionary<string, (DateTime, long, List<(string Path, uint Size, uint WrittenAt)> Files, HashSet<string>? Watched)> _unchecked = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>A sparse checkout marks each file that is not in the folder. More than this are not looked at.</summary>
    const int MaxUnchecked = 1000;

    /// <summary>
    /// Adds changed files that git does not look at to the ignored ones: "git worktree remove" deletes both without a question.
    /// Git tells the changes of a tracked file also in an ignored folder. Then the monitor must watch the folder.
    /// </summary>
    WorkingState AddUnchecked(WorkingState work, WorktreeInfo w, string gitDir)
    {
        var index = new FileInfo(Path.Combine(gitDir, "index"));
        if (!index.Exists) return work;
        if (!_unchecked.TryGetValue(gitDir, out var known) || (known.Item1, known.Item2) != (index.LastWriteTimeUtc, index.Length))
        {
            var (files, watched) = GitFiles.ReadIndex(index.FullName, w.Head.Length == 64 ? 32 : 20);
            _unchecked[gitDir] = known = (index.LastWriteTimeUtc, index.Length, files, watched);
        }
        if (known.Watched is not { Count: 0 }) work = work with { IgnoredFolders = [.. work.IgnoredFolders.Where(f => known.Watched?.Contains(f) == false)] };
        var changed = known.Files.Take(MaxUnchecked).Where(f => new FileInfo(Path.Combine(w.Path, f.Path)) is { Exists: true } now
            && ((uint)now.Length != f.Size || (uint)new DateTimeOffset(now.LastWriteTimeUtc).ToUnixTimeSeconds() != f.WrittenAt)).Select(f => f.Path).ToList();
        return changed.Count == 0 ? work : work with { Ignored = [.. changed.Concat(work.Ignored).Take(WorkingState.MaxIgnored)], IgnoredTotal = work.IgnoredTotal + changed.Count };
    }

    static string? GapIn(string warnings)
    {
        const string start = "warning: could not open directory '";
        var folders = warnings.Split('\n').Where(l => l.StartsWith(start, StringComparison.Ordinal)).Select(l => l[start.Length..].Trim()).ToList();
        return folders.Count == 0 ? null : $"Git could not open {(folders.Count == 1 ? "a folder" : folders.Count.ToString(CultureInfo.InvariantCulture) + " folders")}, and files in it are not known: '{folders[0]}.";
    }

    // ---------- programs that a repository names ----------

    readonly ConcurrentDictionary<string, (DateTimeOffset?, DateTimeOffset?, List<string> Names)> _filters = new(StringComparer.OrdinalIgnoreCase);
    // "git lfs install --local" writes these
    static readonly HashSet<string> KnownFilters = ["", "git-lfs clean -- %f", "git-lfs clean %f", "git-lfs filter-process", "git-lfs filter-process --skip"];

    /// <summary>
    /// Filters from the configuration of the repository itself. git status starts them for each file with a new time, so a copied repository could run
    /// a program with the rights of the user. Filters from the configuration of the user are good.
    /// </summary>
    async Task<List<string>> ForeignFiltersAsync(GitLayout at, string folder, Dictionary<string, string> env, CancellationToken ct)
    {
        (string Dir, string Name)[] files = [(at.CommonDir, "config"), (at.GitDir, "config.worktree")];
        bool Has(string word) => files.Any(f => GitFiles.ConfigHas(f.Dir, f.Name, word));
        bool includes = Has("include");
        if (!includes && !Has("filter") && !(Has("lfs") && Has("extension."))) return [];
        var (a, b) = (GitFiles.WriteTime(Path.Combine(at.CommonDir, "config")), GitFiles.WriteTime(Path.Combine(at.GitDir, "config.worktree")));
        if (!includes && _filters.TryGetValue(at.GitDir, out var known) && (known.Item1, known.Item2) == (a, b)) return known.Names;
        var r = await _git.RunAsync(folder, ["config", "--show-scope", "-z", "--get-regexp", @"^(filter\..*\.(clean|process)|lfs\.extension\..*)$"], env: env, ct: ct).ConfigureAwait(false);
        if (r.ExitCode is not (0 or 1)) throw GitFailedException.Of(["config"], r); // 1 = nothing found
        var f = r.Out.Split('\0'); var names = new HashSet<string>(StringComparer.Ordinal); // scope NUL key LF value NUL
        for (int i = 0; i + 1 < f.Length; i += 2)
            if (f[i] is "local" or "worktree" && f[i + 1].Split('\n', 2) is [var key, .. var value])
                if (key.StartsWith("lfs.", StringComparison.Ordinal)) names.Add("lfs"); // git-lfs starts these programs
                else if (!KnownFilters.Contains(value.Length == 0 ? "" : value[0].Trim())) names.Add(key["filter.".Length..key.LastIndexOf('.')]);
        _filters[at.GitDir] = (a, b, [.. names]);
        return [.. names];
    }

    /// <summary>Other worktrees inside this one (for example .claude/worktrees/x), relative with '/'. Without the exclusion they are "untracked".</summary>
    static List<string> NestedIn(WorktreeInfo w, IReadOnlyList<WorktreeInfo> all)
    {
        var key = PathNorm.Key(w.Path);
        const int maxChars = 20_000; // Windows allows 32,767 for a command line
        int chars = 0;
        // The files in a folder that lost its .git file belong to this one again, also for git
        return all.Where(o => o.Id != w.Id && o.Missing != WorktreeMissing.NoGitFile && PathNorm.Key(o.Path) is var k && k != key && PathNorm.IsUnder(k, key)).Select(o => PathNorm.Native(o.Path)[(key.Length + 1)..].Replace('\\', '/'))
            .TakeWhile(p => (chars += p.Length + 40) < maxChars).ToList();
    }

    /// <summary>
    /// "1 XY sub mH mI mW hH hI path", "2 XY sub mH mI mW hH hI score path" and then the old path, "u XY sub m1 m2 m3 mW h1 h2 h3 path", "? path".
    /// X = index against HEAD, Y = files against index, '.' = no change. "! path" is a file or folder that .gitignore hides.
    /// </summary>
    /// <param name="nested">Other worktrees in this one, from <see cref="NestedIn"/>.</param>
    /// <param name="main">The main checkout. A tool can copy files such as .env from there into each new worktree, and an equal copy is no work.</param>
    /// <param name="edited">Gets the files whose content git compared with the index and found different.</param>
    internal static WorkingState ParseStatus(string text, string root, IReadOnlyList<string>? nested = null, string? main = null, List<string>? edited = null)
    {
        int staged = 0, modified = 0, deleted = 0, untracked = 0, conflicted = 0, total = 0;
        var files = new List<ChangedFile>(); DateTimeOffset? newest = null; var ignored = new List<string>(); int hidden = 0, compared = 0;
        var skip = nested?.Select(n => Path.Combine(root, n.Replace('/', '\\'))).ToList();
        var folders = new List<string>();
        var f = text.Split('\0');
        for (int i = 0; i < f.Length; i++)
        {
            var e = f[i];
            if (e.Length < 3 || e[1] != ' ') continue;
            char status; int fields; bool edit = false;
            switch (e[0])
            {
                case '1' or '2' when e.Length > 4:
                    char x = e[2], y = e[3];
                    if (x != '.') staged++;
                    if (x == 'D' || y == 'D') deleted++; else if (edit = y != '.') modified++;
                    status = y == 'D' || x == 'D' ? 'D' : x is 'A' or 'R' or 'C' ? x : y != '.' ? y : x;
                    fields = e[0] == '1' ? 8 : 9;
                    if (e[0] == '2') i++; // the old path is the next field. It can start with any character.
                    break;
                case 'u': conflicted++; status = 'U'; fields = 10; break;
                case '?': untracked++; status = '?'; fields = 1; break;
                case '!':
                    if (e.EndsWith('/') && folders.Count < WorkingState.MaxIgnoredFolders) folders.Add(e[2..^1]);
                    if (BuildOutput.Contains(e[2..]) || main is not null && !e.EndsWith('/') && compared++ < MaxComparedFiles && GitFiles.AreEqual(Path.Combine(root, e[2..]), Path.Combine(main, e[2..]))) continue;
                    if (e.EndsWith('/') && hidden < MaxSearchedFolders && !GitFiles.HasWork(Path.Combine(root, e[2..]), skip)) continue;
                    if (hidden++ < WorkingState.MaxIgnored) ignored.Add(e[2..]);
                    continue;
                default: continue;
            }
            int at = 0;
            while (fields > 0 && (at = e.IndexOf(' ', at) + 1) > 0) fields--;
            if (fields > 0) continue;
            var path = e[at..];
            if (edit) edited?.Add(path);
            var written = total++ < MaxDatedFiles && status != 'D' ? WriteTime(root, path) : null;
            if (written is not null && (newest is null || written > newest)) newest = written;
            if (files.Count < WorkingState.MaxFiles) files.Add(new(path, status, written));
        }
        return new() { Staged = staged, Modified = modified, Deleted = deleted, Untracked = untracked, Conflicted = conflicted, Total = total, Files = files, Ignored = ignored, IgnoredTotal = hidden, IgnoredFolders = folders, NewestChange = newest, ReadAt = DateTimeOffset.UtcNow };
    }

    /// <summary>git shows a new folder as one entry "folder/". Its own write time does not change when a file in it is edited.</summary>
    static DateTimeOffset? WriteTime(string root, string path)
    {
        try { return path.EndsWith('/') ? GitFiles.NewestWrite(Path.Combine(root, path)) : GitFiles.WriteTime(Path.Combine(root, path)); }
        catch (ArgumentException) { return null; }
    }
}
