using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using AgentRepos.Core.Model;
using AgentRepos.Core.Monitoring;
using Microsoft.Win32.SafeHandles;

namespace AgentRepos.Core.Git;

/// <param name="MainPath">The main checkout. For a bare repository: the git folder, or its parent when it is named ".git".</param>
/// <param name="GitDir">The git folder of the checkout: the same as CommonDir, or an admin folder below "worktrees".</param>
/// <param name="NeedsGitDir">git does not find the repository from the folder of the checkout by itself. It needs GIT_DIR and GIT_WORK_TREE.</param>
internal sealed record GitLayout(string MainPath, string GitDir, string CommonDir, bool IsBare, bool NeedsGitDir = false)
{
    public bool IsReftable => Directory.Exists(Path.Combine(CommonDir, "reftable"));
}

internal sealed record ReflogEntry(string OldOid, string NewOid, DateTimeOffset At, string Message);

/// <param name="At">Creation time. Null when git has no creation line any more.</param>
/// <param name="From">Start point, from "branch: Created from X".</param>
/// <param name="FirstEntry">Oldest line that is left. The branch is not younger than this.</param>
/// <param name="HadCommits">False: the branch only moved to commits that existed already.</param>
internal sealed record BranchBirth(DateTimeOffset? At, string? From, IReadOnlyList<string> FormerNames, DateTimeOffset? FirstEntry, bool StartsWithForeignWork, bool HadCommits, Drop? Drop = null);

/// <summary>The last time that a reset took a branch or a detached HEAD away from commits that were made there.</summary>
/// <param name="Later">Commits that were made after the reset.</param>
internal sealed record Drop(string Tip, IReadOnlyList<string> Later);

/// <summary>What &lt;common&gt;/worktrees/&lt;id&gt; tells about a worktree. For the main checkout the common folder itself has the same files.</summary>
/// <param name="Missing">None: the folder and its .git file are there.</param>
internal sealed record WorktreeFiles(string Id, string Dir, string Path, string? Branch, string? HeadOid, WorktreeMissing Missing, bool Locked, string? LockReason,
    DateTimeOffset? CreatedAt, DateSource CreatedSource, GitOperation Operation, string? CodexThreadId, bool ClaudeDesktopMark)
{
    public bool Exists => Missing == WorktreeMissing.None;
}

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
            else if (File.Exists(dot)) // git stops here too
            {
                if (TargetOf(dot) is not { } t || IsElsewhere(t, d) || !IsGitDir(t)) return null;
                var at = Make(t, d);
                return ReadLine(dot)![7..].TrimStart() is ['/', not '/', ..] ? at with { NeedsGitDir = true } : at; // git of Windows does not know the paths of WSL
            }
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
        string main; bool hidden = false;
        if (Path.GetFileName(common).Equals(".git", StringComparison.OrdinalIgnoreCase))
        {
            main = Path.GetDirectoryName(common)!;
            // Some tools set core.bare by mistake. Then git refuses to work in the main checkout, but its files are still there.
            hidden = bare && File.Exists(Path.Combine(common, "index")) && HasOwnFiles(main);
            bare &= !hidden;
        }
        else if (Core("worktree") is { Length: > 0 } w && FullPath(w, common) is { } tree && !IsElsewhere(tree, common)) main = tree; // submodule
        else if (!bare && gitDir == common && gitDir != folder) main = folder;                        // git init --separate-git-dir
        else (main, bare) = (common, true);
        return new(PathNorm.Native(main), PathNorm.Native(gitDir), PathNorm.Native(common), bare, hidden && gitDir == common);
    }

    /// <summary>Something other than repositories and worktrees is in the folder.</summary>
    static bool HasOwnFiles(string folder)
    {
        try { return new DirectoryInfo(folder).EnumerateFileSystemInfos().Any(e => e.Name != ".git" && (e is FileInfo || !Path.Exists(Path.Combine(e.FullName, ".git")))); }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { return false; }
    }

    static bool IsGitDir(string dir)
    {
        if (!File.Exists(Path.Combine(dir, "HEAD"))) return false;
        var c = CommonDirOf(dir);
        return Directory.Exists(Path.Combine(c, "objects")) && Directory.Exists(Path.Combine(c, "refs"));
    }

    static string CommonDirOf(string gitDir) =>
        ReadLine(Path.Combine(gitDir, "commondir")) is { } c && FullPath(c, gitDir) is { } common && !IsElsewhere(common, gitDir) ? common : gitDir;

    /// <summary>The folder that a ".git" file names, also when it does not exist. Null: not a valid ".git" file.</summary>
    public static string? TargetOf(string dotGitFile) =>
        ReadLine(dotGitFile) is { } line && line.StartsWith("gitdir:", StringComparison.Ordinal) ? FullPath(line[7..].Trim(), Path.GetDirectoryName(dotGitFile)!) : null;

    /// <summary>A path from a file of git. A worktree that git in WSL made has a path of Linux: /mnt/d/x is a folder of Windows, and other ones stay as they are.</summary>
    static string? FullPath(string path, string folder)
    {
        if (path.Length == 0) return null;
        if (path[0] == '/' && !path.StartsWith("//", StringComparison.Ordinal)) return PathNorm.Native(path) is { Length: > 0 } p ? p : path;
        try { return Path.GetFullPath(path, folder); } catch (ArgumentException) { return null; }
    }

    // ---------- other computers ----------

    /// <summary>
    /// The path is on another computer and the repository is not from there. Do not touch such a path: Windows would connect to that computer
    /// and offer the sign-in of the user, and a computer that is switched off costs some seconds each time.
    /// </summary>
    public static bool IsElsewhere(string path, string home) =>
        HostOf(path) is { } host && !host.Equals(HostOf(home), StringComparison.OrdinalIgnoreCase) && !(HostOf(home) is not null && host.Equals(HostOf(FinalPath(home)), StringComparison.OrdinalIgnoreCase));

    /// <summary>The name of the other computer, or the letter of a network drive. Null: the path is on this computer.</summary>
    static string? HostOf(string path)
    {
        if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal)) return path[2..].Split('\\', '/')[0];
        return path is [var letter, ':', ..] && char.IsAsciiLetter(letter) && new DriveInfo(path[..2]) is { DriveType: DriveType.Network } d ? d.Name : null;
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
        if (!at.IsBare && ReadWorktree("", at.CommonDir, at.MainPath, at.CommonDir) is { } main) list.Add(main);
        var root = Path.Combine(at.CommonDir, "worktrees");
        if (!Directory.Exists(root)) return list;
        foreach (var dir in Directory.EnumerateDirectories(root).Order(StringComparer.OrdinalIgnoreCase))
            if (WorktreeOf(dir) is { } path && ReadWorktree(Path.GetFileName(dir), dir, path, at.CommonDir) is { } w) list.Add(w);
        return list;
    }

    /// <summary>The folder that an admin folder names. Null: half-created, being removed, or not a worktree.</summary>
    public static string? WorktreeOf(string adminDir)
    {
        // Relative when worktree.useRelativePaths is set
        if (ReadLine(Path.Combine(adminDir, "gitdir")) is not { } g || FullPath(g, adminDir) is not { } file) return null;
        if (file[0] == '/' && file.LastIndexOf('/') is > 0 and var i) return file[..i]; // a folder of Linux
        return PathNorm.Native(Path.GetDirectoryName(file)) is { Length: > 0 } p ? p : null;
    }

    /// <summary>Why git tools cannot work in a worktree. None: the folder and its .git file are there.</summary>
    /// <param name="home">The git folder of the repository.</param>
    public static WorktreeMissing MissingReason(string path, string home)
    {
        if (path.StartsWith('/')) return WorktreeMissing.NotReachable; // in WSL
        if (IsElsewhere(path, home)) return WorktreeMissing.NetworkPath;
        // A folder without its .git file is lost for git, too. git status in it would answer for another repository.
        if (IsThere(Path.Combine(path, ".git"))) return WorktreeMissing.None;
        if (IsThere(path) && HasWork(path)) return WorktreeMissing.NoGitFile;
        return Directory.Exists(Path.GetPathRoot(path)) ? WorktreeMissing.Deleted : WorktreeMissing.NotReachable;
    }

    /// <summary>Also true when the user has no right to look: then git must tell the reason.</summary>
    static bool IsThere(string path)
    {
        try { File.GetAttributes(path); return true; }
        catch (UnauthorizedAccessException) { return true; }
        catch (Exception x) when (x is IOException or ArgumentException or NotSupportedException) { return false; }
    }

    static WorktreeFiles? ReadWorktree(string id, string dir, string path, string common)
    {
        if (ReadLine(Path.Combine(dir, "HEAD")) is not { } head) return null;
        string? branch = head.StartsWith("ref: " + Heads, StringComparison.Ordinal) ? head[(5 + Heads.Length)..] : null;
        if (branch == ".invalid") branch = null; // the reftable format has the real one in its table
        bool Has(string name) => Path.Exists(Path.Combine(dir, name));
        var log = ReadReflog(Path.Combine(dir, "logs", "HEAD"), firstOnly: true);
        var (at, source) = log.Count > 0 && IsZero(log[0].OldOid) ? (log[0].At, DateSource.Reflog)
            : id.Length > 0 ? (new DateTimeOffset(Directory.GetCreationTimeUtc(dir), TimeSpan.Zero), DateSource.WorktreeFolder)
            : ((DateTimeOffset?)null, DateSource.Unknown);
        var op = Has("rebase-merge") || Has("rebase-apply") ? GitOperation.Rebase // a rebase also makes CHERRY_PICK_HEAD
            : Has("MERGE_HEAD") ? GitOperation.Merge : Has("CHERRY_PICK_HEAD") ? GitOperation.CherryPick
            : Has("REVERT_HEAD") ? GitOperation.Revert : Has("BISECT_LOG") ? GitOperation.Bisect : GitOperation.None;
        bool locked = id.Length > 0 && Has("locked");
        return new(id, dir, path, branch, branch is null && !head.StartsWith("ref:", StringComparison.Ordinal) ? head : null, MissingReason(path, common),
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

    /// <summary>Time of the newest entry. Reads only the end of the file.</summary>
    public static DateTimeOffset? LastEntry(string file)
    {
        try
        {
            using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
            var buf = new byte[4096]; // longer than a line
            fs.Seek(-Math.Min(fs.Length, buf.Length), SeekOrigin.End);
            var lines = Encoding.UTF8.GetString(buf, 0, fs.ReadAtLeast(buf, buf.Length, false)).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            return lines.Length == 0 ? null : ParseReflogLine(lines[^1])?.At;
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { return null; }
    }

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
        return new(known ? entry.At : null, from, former.Distinct().ToList(), entry.At, foreign, commits, DropOf(log.Skip(first), false));
    }

    /// <param name="head">The log is from a detached HEAD. A checkout of another commit leaves commits behind, too.</param>
    public static Drop? DropOf(IEnumerable<ReflogEntry> log, bool head)
    {
        const string checkout = "checkout: moving from ";
        bool own = false; string? tip = null; List<string> later = [];
        (string? Tip, List<string> Later, int Count) before = (null, later, 0); // at the last checkout
        foreach (var e in log)
        {
            bool leaves = head && e.Message.StartsWith(checkout, StringComparison.Ordinal);
            if (leaves && !(e.Message[checkout.Length..].Split(' ')[0] is { Length: 40 or 64 } from && from.All(char.IsAsciiHexDigit)))
            {
                // HEAD was on a branch since the last checkout, and the log of that branch tells about these commits
                (tip, later, own) = (before.Tip, before.Later, false);
                later.RemoveRange(before.Count, later.Count - before.Count);
                continue;
            }
            if (HasMoved(e))
            {
                if (leaves || IsReset(e.Message)) { if (own) (tip, later, own) = (e.OldOid, [], false); }
                else if (MakesCommits(e.Message)) { own = true; later.Add(e.NewOid); }
            }
            if (leaves) before = (tip, later, later.Count);
        }
        return tip is null ? null : new(tip, later);
    }

    /// <summary>The commits that were made here. A fetch or a checkout also brings new commits, but others made them.</summary>
    public static IEnumerable<ReflogEntry> OwnCommits(IEnumerable<ReflogEntry> log) => log.Where(e => HasMoved(e) && MakesCommits(e.Message));

    /// <summary>False: nothing moved, or this line is the creation.</summary>
    static bool HasMoved(ReflogEntry e) => e.OldOid != e.NewOid && !(IsZero(e.OldOid) && !e.Message.StartsWith("commit", StringComparison.Ordinal));
    static bool MakesCommits(string m) => !OnlyMoves(m) && !FromOthers(m);
    static bool FromOthers(string m) => m.StartsWith("fetch", StringComparison.Ordinal) || m.StartsWith("clone", StringComparison.Ordinal) || m.StartsWith("branch: Created from", StringComparison.Ordinal)
        || m.StartsWith("checkout", StringComparison.Ordinal) || m.Contains("(start): ", StringComparison.Ordinal) || m.Contains("(abort): ", StringComparison.Ordinal);
    static bool IsReset(string m) => m.StartsWith("branch: Reset to", StringComparison.Ordinal) || m.StartsWith("reset: moving to", StringComparison.Ordinal) || m.EndsWith(": forced-update", StringComparison.Ordinal);

    /// <summary>These messages say that the branch went to a commit that existed already.</summary>
    static bool OnlyMoves(string m) => IsReset(m) || m.StartsWith("Branch: ", StringComparison.Ordinal) || m.StartsWith("rebase finished", StringComparison.Ordinal)
        || m.Contains("(finish): ", StringComparison.Ordinal) /* "rebase" and "pull --rebase" */ || m.EndsWith(": Fast-forward", StringComparison.Ordinal);

    public static List<ReflogEntry> ReadBranchLog(string common, string branch) => ReadReflog(LogOf(common, Heads + branch));
    public static string LogOf(string common, string refName) => Path.Combine(common, "logs", refName.Replace('/', Path.DirectorySeparatorChar));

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

    /// <summary>Commits that the last fetch or pull in the main checkout found on a remote of the configuration.</summary>
    public static IEnumerable<string> ReadFetched(string common)
    {
        if (ReadText(Path.Combine(common, "FETCH_HEAD")) is not { Length: > 0 } text) return [];
        // git writes the address without these ends and without a password
        static string Short(string url) => WithoutSecrets(url).TrimEnd('/') is var u && u.EndsWith(".git", StringComparison.Ordinal) ? u[..^4] : u;
        var remotes = ReadConfig(common, out _).Where(c => c is { Section: "remote", Key: "url" }).Select(c => Short(c.Value)).ToHashSet(StringComparer.Ordinal);
        return text.Split('\n').Select(l => l.Split('\t')).Where(f => f is [{ Length: 40 or 64 }, _, var from] && from.StartsWith("branch '", StringComparison.Ordinal)
            && from.LastIndexOf("' of ", StringComparison.Ordinal) is > 0 and var i && remotes.Contains(Short(from[(i + 5)..]))).Select(f => f[0]);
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

    /// <summary>The folder is the root of a checkout and a real part of the worktree. A link leads to files that are not in it.</summary>
    /// <param name="path">From the index, relative with '/'.</param>
    public static bool IsCheckedOut(string worktree, string path)
    {
        if (path.Length == 0 || Path.IsPathRooted(path) || path.Split('/').Contains("..")) return false;
        try
        {
            var at = worktree;
            foreach (var part in path.Split('/')) if (File.GetAttributes(at = Path.Combine(at, part)).HasFlag(FileAttributes.ReparsePoint)) return false;
            return IsThere(Path.Combine(at, ".git"));
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    /// <summary>
    /// The setting "ignore" of the submodules by path: the project or the user does not want to see new files ("untracked") or any changes ("dirty", "all").
    /// The empty path has the value for all others.
    /// </summary>
    public static Dictionary<string, string> ReadIgnoreSettings(string worktree, string common)
    {
        var res = new Dictionary<string, string>(StringComparer.Ordinal);
        var own = ReadConfig(common, out _);
        if (own.LastOrDefault(c => c is { Section: "diff", Key: "ignoresubmodules" }).Value is { } all) res[""] = all;
        foreach (var m in ReadConfig(worktree, out _, ".gitmodules").Where(c => c.Section == "submodule" && c.Sub is not null).GroupBy(c => c.Sub))
            if (m.LastOrDefault(c => c.Key == "path").Value is { Length: > 0 } path && (own.LastOrDefault(c => c.Section == "submodule" && c.Sub == m.Key && c.Key == "ignore").Value ?? m.LastOrDefault(c => c.Key == "ignore").Value) is { } value) res[path] = value;
        return res;
    }

    /// <summary>The text of a configuration file has a word. Not exact, but it needs no process: git must only be asked when this is true.</summary>
    public static bool ConfigHas(string gitDir, string name, string word) => ReadText(Path.Combine(gitDir, name))?.Contains(word, StringComparison.OrdinalIgnoreCase) == true;

    internal static List<(string Section, string? Sub, string Key, string Value)> ReadConfig(string folder, out bool includes, string name = "config")
    {
        var list = new List<(string, string?, string, string)>();
        string section = ""; string? sub = null; includes = false;
        var lines = (ReadText(Path.Combine(folder, name)) ?? "").Split('\n');
        for (int n = 0; n < lines.Length; n++)
        {
            var l = lines[n].Trim();
            if (l.Length > 0 && l[0] == '[')
            {
                int i = 1; bool quoted = false; var title = new StringBuilder(); StringBuilder? inner = null;
                for (; i < l.Length && (quoted || l[i] != ']'); i++)
                    if (l[i] == '"') { quoted = !quoted; inner ??= new(); }
                    else if (quoted) { if (l[i] == '\\' && i + 1 < l.Length) i++; inner!.Append(l[i]); }
                    else if (!char.IsWhiteSpace(l[i])) title.Append(l[i]);
                section = title.ToString().ToLowerInvariant(); sub = inner?.ToString();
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
                    else if (!e.Attributes.HasFlag(FileAttributes.ReparsePoint) && e.Name != ".git" && !NoiseFolders.Default.Contains(e.Name, StringComparer.OrdinalIgnoreCase)) todo.Enqueue(sub);
                }
            }
            catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }
        return newest == default ? WriteTime(folder) : new DateTimeOffset(newest, TimeSpan.Zero);
    }

    /// <summary>The same content. Only for small files, and false when one of them cannot be read.</summary>
    public static bool AreEqual(string a, string b)
    {
        try
        {
            return new FileInfo(a) is { Exists: true, Length: <= 1 << 20 } x && new FileInfo(b) is { Exists: true } y && x.Length == y.Length && ReadBytes(a).AsSpan().SequenceEqual(ReadBytes(b));
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Is there a file that is not build output? A folder that cannot be searched, or not to its end, counts as "yes".</summary>
    /// <param name="skip">Full paths of folders that are not a part of this one, for example other worktrees.</param>
    public static bool HasWork(string folder, IReadOnlyCollection<string>? skip = null, int limit = 1000)
    {
        var todo = new Queue<DirectoryInfo>(); todo.Enqueue(new(folder));
        while (todo.TryDequeue(out var d))
            try
            {
                foreach (var e in d.EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false }))
                {
                    if (--limit < 0) return true;
                    if (BuildOutput.Is(e.Name) || d.Name.Equals(".claude", StringComparison.OrdinalIgnoreCase) && BuildOutput.Contains(".claude/" + e.Name) || skip?.Contains(e.FullName, StringComparer.OrdinalIgnoreCase) == true) continue;
                    if (e is not DirectoryInfo sub) return true;
                    if (!e.Attributes.HasFlag(FileAttributes.ReparsePoint)) todo.Enqueue(sub);
                }
            }
            catch (DirectoryNotFoundException) { }
            catch (Exception x) when (x is IOException or UnauthorizedAccessException) { return true; }
        return false;
    }

    /// <summary>
    /// Unchecked: files that the user or an agent marked with "git update-index --skip-worktree" or "--assume-unchanged", with their size and write time at
    /// the last check. git status leaves out their changes. Links: folders that are a repository of their own, thus submodules and the repositories that
    /// "git add ." found. Reads the index file, because "git ls-files" would be one more process for each worktree.
    /// </summary>
    /// <returns>Watched: folders that lead to a tracked file in "bin", "obj" and so on, relative with '/'. Null when the index cannot be read.</returns>
    public static (List<(string Path, uint Size, uint WrittenAt)> Unchecked, List<string> Links, HashSet<string>? Watched) ReadIndex(string indexFile, int oidBytes)
    {
        const uint gitlink = 0xE000;
        var res = new List<(string, uint, uint)>(); var links = new List<string>(); var watched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            ReadOnlySpan<byte> all = ReadBytes(indexFile);
            static uint Int(ReadOnlySpan<byte> s) => BinaryPrimitives.ReadUInt32BigEndian(s);
            var version = Int(all[4..]);
            if (!all.StartsWith("DIRC"u8) || version is < 2 or > 4) return (res, links, null);
            var name = new List<byte>(); // version 4 stores only the difference to the name before
            byte[] folder = []; // of the entry before: most files follow another one in the same folder
            int at = 12;
            for (uint n = Int(all[8..]); n > 0; n--)
            {
                var e = all[at..]; int size = 40 + oidBytes;
                int flags = BinaryPrimitives.ReadUInt16BigEndian(e[size..]); size += 2;
                int more = (flags & 0x4000) != 0 ? BinaryPrimitives.ReadUInt16BigEndian(e[size..]) : 0; if ((flags & 0x4000) != 0) size += 2;
                if (version == 4)
                {
                    int b = e[size++], cut = b & 127;
                    while ((b & 128) != 0) { b = e[size++]; cut = ((cut + 1) << 7) | (b & 127); }
                    name.RemoveRange(name.Count - cut, cut);
                }
                int length = e[size..].IndexOf((byte)0);
                bool marked = (flags & 0x8000) != 0 || (more & 0x4000) != 0, link = Int(e[24..]) == gitlink;
                if (version == 4) name.AddRange(e.Slice(size, length));
                var path = version == 4 ? CollectionsMarshal.AsSpan(name) : e.Slice(size, length);
                if (link) links.Add(Encoding.UTF8.GetString(path)); else if (marked) res.Add((Encoding.UTF8.GetString(path), Int(e[36..]), Int(e[8..])));
                var parent = path[..Math.Max(0, path.LastIndexOf((byte)'/'))];
                if (!parent.SequenceEqual(folder) && Encoding.UTF8.GetString(folder = parent.ToArray()) is var f && NoiseFolders.IsIn(f, '/'))
                    while (watched.Add(f) && f.LastIndexOf('/') is > 0 and var cut) f = f[..cut];
                at += version == 4 ? size + length + 1 : (size + length + 8) & ~7;
            }
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException or ArgumentException or IndexOutOfRangeException) { return (res, links, null); }
        return (res, links, watched);
    }

    /// <summary>The number of bytes of an object id in this repository.</summary>
    public static int OidBytes(string common) => ReadConfig(common, out _).Any(c => c is { Section: "extensions", Key: "objectformat", Value: "sha256" }) ? 32 : 20;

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

    /// <summary>Does not stop another program that writes or replaces the file at the same time.</summary>
    static byte[] ReadBytes(string file)
    {
        using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
        var bytes = new byte[fs.Length]; fs.ReadExactly(bytes);
        return bytes;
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
