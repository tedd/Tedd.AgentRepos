using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using AgentRepos.Core.Model;
using Microsoft.Win32.SafeHandles;

namespace AgentRepos.Core.Git;

/// <param name="MainPath">The main checkout. For a bare repository: the git folder, or its parent when it is named ".git".</param>
/// <param name="GitDir">The git folder of the checkout: the same as CommonDir, or an admin folder below "worktrees".</param>
internal sealed record GitLayout(string MainPath, string GitDir, string CommonDir, bool IsBare)
{
    public bool IsReftable => Directory.Exists(Path.Combine(CommonDir, "reftable"));
}

internal sealed record ReflogEntry(string OldOid, string NewOid, DateTimeOffset At, string Message);

/// <param name="At">Creation time. Null when git has no creation line any more.</param>
/// <param name="From">Start point, from "branch: Created from X".</param>
/// <param name="FirstEntry">Oldest line that is left. The branch is not younger than this.</param>
/// <param name="HadCommits">False: the branch only moved to commits that existed already.</param>
internal sealed record BranchBirth(DateTimeOffset? At, string? From, IReadOnlyList<string> FormerNames, DateTimeOffset? FirstEntry, bool StartsWithForeignWork, bool HadCommits);

/// <summary>What &lt;common&gt;/worktrees/&lt;id&gt; tells about a worktree. For the main checkout the common folder itself has the same files.</summary>
internal sealed record WorktreeFiles(string Id, string Dir, string Path, string? Branch, string? HeadOid, bool Exists, bool Locked, string? LockReason,
    DateTimeOffset? CreatedAt, DateSource CreatedSource, GitOperation Operation, string? CodexThreadId, bool ClaudeDesktopMark);

/// <summary>
/// Reads the files of a git folder without a git process: worktrees, reflogs, refs, and the remote address.
/// git writes these files by rename, so a reader never blocks it.
/// </summary>
internal static partial class GitFiles
{
    const string Heads = "refs/heads/";

    // ---------- where is the repository ----------

    /// <param name="up">Also look in the parent folders, as git does.</param>
    public static GitLayout? Find(string path, bool up)
    {
        for (var d = path; d is not null; d = up ? Path.GetDirectoryName(d) : null)
        {
            var dot = Path.Combine(d, ".git");
            if (Directory.Exists(dot)) { if (IsGitDir(dot)) return Make(dot, d); }
            else if (File.Exists(dot)) return TargetOf(dot) is { } t && IsGitDir(t) ? Make(t, d) : null; // git stops here too
            if (IsGitDir(d)) return Make(d, d);
        }
        return null;
    }

    static GitLayout Make(string gitDir, string folder)
    {
        var common = CommonDirOf(gitDir);
        var config = ReadConfig(common, out _);
        string? Core(string key) => config.LastOrDefault(c => c.Section == "core" && c.Key == key).Value;
        var bare = Core("bare") is "true" or "1" or "yes" or "on";
        string main;
        if (Path.GetFileName(common).Equals(".git", StringComparison.OrdinalIgnoreCase)) main = Path.GetDirectoryName(common)!;
        else if (Core("worktree") is { Length: > 0 } w) main = Path.GetFullPath(w, common);           // submodule
        else if (!bare && gitDir == common && gitDir != folder) main = folder;                        // git init --separate-git-dir
        else (main, bare) = (common, true);
        return new(PathNorm.Native(main), PathNorm.Native(gitDir), PathNorm.Native(common), bare);
    }

    static bool IsGitDir(string dir)
    {
        if (!File.Exists(Path.Combine(dir, "HEAD"))) return false;
        var c = CommonDirOf(dir);
        return Directory.Exists(Path.Combine(c, "objects")) && Directory.Exists(Path.Combine(c, "refs"));
    }

    static string CommonDirOf(string gitDir) =>
        ReadLine(Path.Combine(gitDir, "commondir")) is { Length: > 0 } c ? Path.GetFullPath(c, gitDir) : gitDir;

    /// <summary>The folder that a ".git" file names, also when it does not exist. Null: not a valid ".git" file.</summary>
    public static string? TargetOf(string dotGitFile)
    {
        if (ReadLine(dotGitFile) is not { } line || !line.StartsWith("gitdir:", StringComparison.Ordinal)) return null;
        var t = line[7..].Trim();
        try { return t.Length == 0 ? null : Path.GetFullPath(t, Path.GetDirectoryName(dotGitFile)!); } catch (ArgumentException) { return null; }
    }

    /// <summary>Resolves junctions, links and 8.3 names in every part of the path. The path itself when that is not possible.</summary>
    public static unsafe string FinalPath(string path)
    {
        const uint readAttributes = 0x80, shareAll = 7, openExisting = 3, backupSemantics = 0x02000000;
        using var h = CreateFile(path, readAttributes, shareAll, 0, openExisting, backupSemantics, 0);
        if (h.IsInvalid) return PathNorm.Native(path);
        var buf = new char[1024];
        while (true)
        {
            uint n;
            fixed (char* p = buf) n = GetFinalPathNameByHandle(h, p, (uint)buf.Length, 0);
            if (n == 0) return PathNorm.Native(path);
            if (n < buf.Length) return PathNorm.Native(new string(buf, 0, (int)n));
            buf = new char[n + 1];
        }
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFile(string name, uint access, uint share, nint securityAttributes, uint disposition, uint flags, nint template);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true)]
    private static unsafe partial uint GetFinalPathNameByHandle(SafeFileHandle h, char* buf, uint len, uint flags);

    // ---------- worktrees ----------

    /// <summary>The main checkout first (not for a bare repository), then &lt;common&gt;/worktrees/*.</summary>
    public static List<WorktreeFiles> ReadWorktrees(GitLayout at)
    {
        var list = new List<WorktreeFiles>();
        if (!at.IsBare && ReadWorktree("", at.CommonDir, at.MainPath) is { } main) list.Add(main);
        var root = Path.Combine(at.CommonDir, "worktrees");
        if (!Directory.Exists(root)) return list;
        foreach (var dir in Directory.EnumerateDirectories(root).Order(StringComparer.OrdinalIgnoreCase))
            if (WorktreeOf(dir) is { } path && ReadWorktree(Path.GetFileName(dir), dir, path) is { } w) list.Add(w);
        return list;
    }

    /// <summary>The folder that an admin folder names. Null: half-created, being removed, or not a worktree.</summary>
    public static string? WorktreeOf(string adminDir) =>
        // Relative when worktree.useRelativePaths is set
        ReadLine(Path.Combine(adminDir, "gitdir")) is { Length: > 0 } g ? PathNorm.Native(Path.GetDirectoryName(Path.GetFullPath(g, adminDir))) : null;

    static WorktreeFiles? ReadWorktree(string id, string dir, string path)
    {
        if (ReadLine(Path.Combine(dir, "HEAD")) is not { } head) return null;
        string? branch = head.StartsWith("ref: " + Heads, StringComparison.Ordinal) ? head[(5 + Heads.Length)..] : null;
        if (branch == ".invalid") branch = null; // the reftable format has the real one in its table
        // A folder without its .git file is lost for git, too. git status in it would answer for another repository.
        bool exists = Path.Exists(Path.Combine(path, ".git"));
        bool Has(string name) => Path.Exists(Path.Combine(dir, name));
        var log = ReadReflog(Path.Combine(dir, "logs", "HEAD"), firstOnly: true);
        var (at, source) = log.Count > 0 && IsZero(log[0].OldOid) ? (log[0].At, DateSource.Reflog)
            : id.Length > 0 ? (new DateTimeOffset(Directory.GetCreationTimeUtc(dir), TimeSpan.Zero), DateSource.WorktreeFolder)
            : ((DateTimeOffset?)null, DateSource.Unknown);
        var op = Has("rebase-merge") || Has("rebase-apply") ? GitOperation.Rebase // a rebase also makes CHERRY_PICK_HEAD
            : Has("MERGE_HEAD") ? GitOperation.Merge : Has("CHERRY_PICK_HEAD") ? GitOperation.CherryPick
            : Has("REVERT_HEAD") ? GitOperation.Revert : Has("BISECT_LOG") ? GitOperation.Bisect : GitOperation.None;
        bool locked = id.Length > 0 && Has("locked");
        return new(id, dir, path, branch, branch is null && !head.StartsWith("ref:", StringComparison.Ordinal) ? head : null, exists,
            locked, locked && ReadText(Path.Combine(dir, "locked"))?.Trim() is { Length: > 0 } why ? why : null,
            at, source, op, CodexThread(Path.Combine(dir, "codex-thread.json")), id.Length > 0 && Has("claude-desktop-worktree"));
    }

    static string? CodexThread(string file)
    {
        if (ReadText(file) is not { } json) return null;
        try
        {
            using var d = JsonDocument.Parse(json);
            return d.RootElement.ValueKind == JsonValueKind.Object && d.RootElement.TryGetProperty("ownerThreadId", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null;
        }
        catch (JsonException) { return null; }
    }

    // ---------- reflogs ----------

    public static bool IsZero(string oid) => oid.Length > 0 && oid.AsSpan().Trim('0').IsEmpty;

    /// <summary>Oldest entry first. An empty file is normal: gc removes old entries.</summary>
    public static List<ReflogEntry> ReadReflog(string file, bool firstOnly = false)
    {
        var list = new List<ReflogEntry>();
        try
        {
            using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, firstOnly ? 1024 : 8192);
            using var sr = new StreamReader(fs, Encoding.UTF8, false, firstOnly ? 1024 : 8192);
            while (sr.ReadLine() is { } line)
            {
                if (ParseReflogLine(line) is not { } e) continue;
                list.Add(e);
                if (firstOnly) break;
            }
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }
        return list;
    }

    /// <summary>"&lt;old&gt; &lt;new&gt; &lt;name&gt; &lt;mail&gt; &lt;unix&gt; &lt;zone&gt;\t&lt;message&gt;". The message can be missing, and then the tab is too.</summary>
    static ReflogEntry? ParseReflogLine(string line)
    {
        int tab = line.IndexOf('\t');
        var head = tab < 0 ? line : line[..tab];
        int a = head.IndexOf(' '), b = a < 0 ? -1 : head.IndexOf(' ', a + 1);
        int gt = head.LastIndexOf('>'); // names can contain spaces: go on behind the mail address
        if (b < 0 || gt < b) return null;
        var when = head[(gt + 1)..].Trim().Split(' ');
        return Unix(when[0]) is { } t ? new(head[..a], head[(a + 1)..b], t, tab < 0 ? "" : line[(tab + 1)..]) : null;
    }

    /// <summary>Creation line, former names and activity of a branch. Renames keep the file, so follow them.</summary>
    public static BranchBirth BirthOf(string branch, List<ReflogEntry> log)
    {
        const string renamed = "Branch: renamed refs/heads/", copied = "Branch: copied refs/heads/", created = "branch: Created from ";
        if (log.Count == 0) return new(null, null, [], null, false, true);
        var former = new List<string>(); int first = 0; bool isCopy = false;
        for (int i = 0; i < log.Count; i++)
        {
            var m = log[i].Message;
            // "git branch -c a b" copies the whole log of a: b was born at this line
            if (m.StartsWith(copied, StringComparison.Ordinal) && m.EndsWith(" to refs/heads/" + branch, StringComparison.Ordinal)) { first = i; isCopy = true; former.Clear(); }
            else if (m.StartsWith(renamed, StringComparison.Ordinal) && m.IndexOf(" to refs/heads/", StringComparison.Ordinal) is > 0 and var to) former.Add(m[renamed.Length..to]);
        }
        former.RemoveAll(n => n == branch);
        var entry = log[first];
        bool known = isCopy || IsZero(entry.OldOid);
        var from = known && entry.Message.StartsWith(created, StringComparison.Ordinal) ? entry.Message[created.Length..] : null;
        // A fetch, a clone, or a checkout of a remote branch brings commits that others made
        bool foreign = entry.Message.StartsWith("fetch", StringComparison.Ordinal) || entry.Message.StartsWith("clone", StringComparison.Ordinal)
            || from is not null && former.Append(branch).Any(n => from.EndsWith("/" + n, StringComparison.Ordinal) && (from.StartsWith("refs/remotes/", StringComparison.Ordinal) || from.Count(c => c == '/') == n.Count(c => c == '/') + 1));
        bool commits = entry.Message.StartsWith("commit", StringComparison.Ordinal) || log.Skip(first + 1).Any(e => e.OldOid != e.NewOid && !OnlyMoves(e.Message));
        return new(known ? entry.At : null, from, former.Distinct().ToList(), entry.At, foreign, commits);
    }

    /// <summary>These messages say that the branch went to a commit that existed already.</summary>
    static bool OnlyMoves(string m) => m.StartsWith("branch: Reset to", StringComparison.Ordinal) || m.StartsWith("reset: moving to", StringComparison.Ordinal)
        || m.StartsWith("Branch: ", StringComparison.Ordinal) || m.StartsWith("rebase (finish)", StringComparison.Ordinal) || m.StartsWith("rebase finished", StringComparison.Ordinal)
        || m.EndsWith(": Fast-forward", StringComparison.Ordinal);

    public static List<ReflogEntry> ReadBranchLog(string common, string branch) =>
        ReadReflog(Path.Combine(common, "logs", "refs", "heads", branch.Replace('/', Path.DirectorySeparatorChar)));

    // ---------- refs and configuration ----------

    /// <summary>Refs below a prefix, for example "refs/heads/", from the loose files and packed-refs. Not for the reftable format.</summary>
    public static Dictionary<string, string> ReadRefs(string common, string prefix)
    {
        var refs = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in (ReadText(Path.Combine(common, "packed-refs")) ?? "").Split('\n'))
        {
            if (line.Length == 0 || line[0] is '#' or '^') continue; // ^ = the commit of the tag above
            int sp = line.IndexOf(' ');
            if (sp > 0 && line.AsSpan(sp + 1).StartsWith(prefix, StringComparison.Ordinal)) refs[line[(sp + 1)..].TrimEnd()] = line[..sp];
        }
        var dir = Path.Combine(common, prefix.TrimEnd('/').Replace('/', Path.DirectorySeparatorChar));
        if (!Directory.Exists(dir)) return refs;
        foreach (var f in Directory.EnumerateFiles(dir, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 }))
            if (!f.EndsWith(".lock", StringComparison.Ordinal) && ReadLine(f) is { Length: >= 40 } oid && !oid.StartsWith("ref:", StringComparison.Ordinal))
                refs[prefix + Path.GetRelativePath(dir, f).Replace('\\', '/')] = oid;
        return refs;
    }

    /// <summary>Target of a symbolic ref, for example refs/remotes/origin/HEAD.</summary>
    public static string? SymbolicRef(string common, string name) =>
        ReadLine(Path.Combine(common, name)) is { } l && l.StartsWith("ref: ", StringComparison.Ordinal) ? l[5..].Trim() : null;

    /// <summary>Address of origin, else of the first remote. Null: there is no remote.</summary>
    /// <param name="incomplete">The configuration includes other files, which are not read here.</param>
    public static string? RemoteUrl(string common, out bool incomplete)
    {
        var urls = ReadConfig(common, out incomplete).Where(c => c is { Section: "remote", Key: "url", Value.Length: > 0 }).ToList();
        var url = urls.FirstOrDefault(c => c.Sub == "origin").Value ?? urls.FirstOrDefault().Value;
        if (url is not null) incomplete = false;
        return url is null ? null : WithoutSecrets(url);
    }

    /// <summary>An address can hold a token: https://user:token@host/x. Only the name of an ssh account is needed.</summary>
    internal static string WithoutSecrets(string url)
    {
        int s = url.IndexOf("://", StringComparison.Ordinal);
        if (s < 0) return url;
        s += 3;
        int end = url.IndexOf('/', s); if (end < 0) end = url.Length;
        int at = url.LastIndexOf('@', end - 1, end - s);
        if (at < 0) return url;
        var user = url[s..at];
        bool ssh = url.StartsWith("ssh", StringComparison.OrdinalIgnoreCase) || url.StartsWith("git+ssh", StringComparison.OrdinalIgnoreCase);
        return url[..s] + (ssh ? user.Split(':')[0] + "@" : "") + url[(at + 1)..];
    }

    internal static List<(string Section, string? Sub, string Key, string Value)> ReadConfig(string common, out bool includes)
    {
        var list = new List<(string, string?, string, string)>();
        string section = ""; string? sub = null; includes = false;
        var lines = (ReadText(Path.Combine(common, "config")) ?? "").Split('\n');
        for (int n = 0; n < lines.Length; n++)
        {
            var l = lines[n].Trim();
            if (l.Length > 0 && l[0] == '[')
            {
                int i = 1; bool quoted = false; var name = new StringBuilder(); StringBuilder? inner = null;
                for (; i < l.Length && (quoted || l[i] != ']'); i++)
                    if (l[i] == '"') { quoted = !quoted; inner ??= new(); }
                    else if (quoted) { if (l[i] == '\\' && i + 1 < l.Length) i++; inner!.Append(l[i]); }
                    else if (!char.IsWhiteSpace(l[i])) name.Append(l[i]);
                section = name.ToString().ToLowerInvariant(); sub = inner?.ToString();
                includes |= section is "include" or "includeif";
                l = i + 1 < l.Length ? l[(i + 1)..].Trim() : "";
            }
            if (l.Length == 0 || l[0] is '#' or ';') continue;
            int eq = l.IndexOf('=');
            if (eq < 0) { list.Add((section, sub, l.ToLowerInvariant(), "true")); continue; }
            var value = new StringBuilder(); bool q = false; int keep = 0; var key = l[..eq].Trim().ToLowerInvariant(); var v = l[(eq + 1)..].TrimStart();
            for (int i = 0; i < v.Length; i++)
            {
                char c = v[i];
                if (c == '"') { q = !q; keep = value.Length; continue; }
                if (!q && (c is '#' or ';')) break;
                if (c == '\\')
                {
                    if (i + 1 == v.Length) { if (n + 1 < lines.Length) { v = lines[++n].TrimEnd('\r'); i = -1; } continue; } // goes on in the next line
                    c = v[++i] switch { 'n' => '\n', 't' => '\t', 'b' => '\b', var x => x };
                    value.Append(c); keep = value.Length; continue;
                }
                value.Append(c);
                if (q || !char.IsWhiteSpace(c)) keep = value.Length;
            }
            value.Length = keep;
            list.Add((section, sub, key, value.ToString()));
        }
        return list;
    }

    // ---------- helpers ----------

    /// <summary>Newest write time in a folder. Stops after <paramref name="limit"/> entries, does not follow links, and leaves out build output.</summary>
    public static DateTimeOffset? NewestWrite(string folder, int limit = 2000)
    {
        DateTime newest = default;
        var todo = new Queue<DirectoryInfo>(); todo.Enqueue(new(folder));
        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 };
        for (bool top = true; limit > 0 && todo.TryDequeue(out var d); top = false)
            try
            {
                if (!top && Path.Exists(Path.Combine(d.FullName, ".git"))) continue; // another worktree or repository: not the work of this one
                foreach (var e in d.EnumerateFileSystemInfos("*", options))
                {
                    if (--limit < 0) break;
                    if (e is not DirectoryInfo sub) { if (e.LastWriteTimeUtc > newest) newest = e.LastWriteTimeUtc; }
                    else if (!e.Attributes.HasFlag(FileAttributes.ReparsePoint) && e.Name != ".git" && !Monitoring.NoiseFolders.Default.Contains(e.Name, StringComparer.OrdinalIgnoreCase)) todo.Enqueue(sub);
                }
            }
            catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }
        return newest == default ? WriteTime(folder) : new DateTimeOffset(newest, TimeSpan.Zero);
    }

    /// <summary>Null when the file does not exist.</summary>
    public static DateTimeOffset? WriteTime(string path)
    {
        try { return Path.Exists(path) ? new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero) : null; }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    public static DateTimeOffset? Unix(string s) =>
        long.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var t) && t is > -62135596800 and < 253402300800 ? DateTimeOffset.FromUnixTimeSeconds(t) : null;

    static string? ReadLine(string file)
    {
        var t = ReadText(file); if (t is null) return null;
        int nl = t.IndexOf('\n');
        return (nl < 0 ? t : t[..nl]).TrimEnd('\r', ' ');
    }

    static string? ReadText(string file)
    {
        try
        {
            using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            return sr.ReadToEnd();
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { return null; }
    }
}
