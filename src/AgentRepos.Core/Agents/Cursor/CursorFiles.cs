using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentRepos.Core.Model;

namespace AgentRepos.Core.Agents.Cursor;

/// <summary>Finds transcripts and command line chats on disk. Opens only "meta.json"; credentials lie in the same folders.</summary>
internal sealed class CursorFiles(string projects, string chats)
{
    const string Transcripts = "agent-transcripts", Subagents = "subagents";
    static readonly EnumerationOptions Flat = new() { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };

    public string Projects => projects;
    public string Chats => chats;

    /// <summary>All transcripts: projects/(slug)/agent-transcripts/(chat)/(chat).jsonl, and "subagents" beside it.</summary>
    public List<TranscriptFile> All(CancellationToken ct)
    {
        var folders = Folders(projects).SelectMany(p => Folders(Path.Combine(p, Transcripts))).ToList();
        var found = new List<TranscriptFile>();
        Parallel.ForEach(folders, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, () => new List<TranscriptFile>(),
            (f, _, l) => { InChat(f, l); return l; }, l => { lock (found) found.AddRange(l); });
        return found;
    }

    /// <summary>The transcripts in the folders and files that a change report names.</summary>
    public List<TranscriptFile> Changed(IEnumerable<string> paths, CancellationToken ct)
    {
        var l = new List<TranscriptFile>();
        foreach (var path in paths)
        {
            ct.ThrowIfCancellationRequested();
            var rel = Path.GetRelativePath(projects, path);
            if (rel == ".") return All(ct);
            if (rel.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(rel)) continue;
            var parts = rel.Split(Path.DirectorySeparatorChar);
            if (parts.Length > 1 && !parts[1].Equals(Transcripts, StringComparison.OrdinalIgnoreCase)) continue;
            if (parts.Length <= 2) foreach (var c in Folders(Path.Combine(projects, parts[0], Transcripts))) InChat(c, l);
            // Always the folder of the main chat: a report for "subagents" costs only one more listing.
            else InChat(Path.Combine(projects, parts[0], Transcripts, parts[2]), l);
        }
        return [.. l.DistinctBy(f => f.Path, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>The transcripts of one chat in all project folders.</summary>
    public List<TranscriptFile> OfChat(string id)
    {
        var l = new List<TranscriptFile>();
        foreach (var p in Folders(projects)) if (Path.Combine(p, Transcripts, id) is var f && Directory.Exists(f)) InChat(f, l);
        l.RemoveAll(f => f.ParentId is not null);
        return l;
    }

    static void InChat(string folder, List<TranscriptFile> to)
    {
        var chat = Path.GetFileName(folder);
        var slug = Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(folder)))!;
        try
        {
            bool sub = false;
            foreach (var e in new DirectoryInfo(folder).EnumerateFileSystemInfos("*", Flat))
                if (e is FileInfo f) { if (f.Extension.Equals(".jsonl", StringComparison.OrdinalIgnoreCase)) to.Add(Make(f, null)); }
                else sub |= e.Name.Equals(Subagents, StringComparison.OrdinalIgnoreCase);
            if (sub) foreach (var f in new DirectoryInfo(Path.Combine(folder, Subagents)).EnumerateFiles("*.jsonl", Flat)) to.Add(Make(f, chat));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }

        TranscriptFile Make(FileInfo f, string? parent)
        {
            var id = Path.GetFileNameWithoutExtension(f.Name);
            return new(f.FullName, id, parent == id ? null : parent, slug, f.Length, f.LastWriteTimeUtc.Ticks);
        }
    }

    static List<string> Folders(string folder)
    {
        try { return Directory.Exists(folder) ? [.. Directory.EnumerateDirectories(folder, "*", Flat)] : []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>
    /// The chats of the command line: chats/(md5 of the folder)/(chat)/meta.json. Some chats have no "meta.json". Their folder is that
    /// of a chat beside them, because both have the same hash.
    /// </summary>
    public Dictionary<string, CliChat> CommandLineChats()
    {
        var all = new Dictionary<string, CliChat>(StringComparer.OrdinalIgnoreCase);
        var chatsByFolder = Folders(chats).SelectMany(Folders).AsParallel().WithDegreeOfParallelism(4).Select(f => (Group: Path.GetDirectoryName(f)!, Chat: ReadMeta(f)));
        foreach (var group in chatsByFolder.AsEnumerable().GroupBy(c => c.Group, c => c.Chat))
        {
            var members = group.OrderBy(m => m.Id, StringComparer.Ordinal).ToList();
            var hash = Path.GetFileName(group.Key);
            var folder = members.Select(m => m.Folder).FirstOrDefault(f => f is not null && Md5(f).Equals(hash, StringComparison.OrdinalIgnoreCase)) ?? members.Select(m => m.Folder).FirstOrDefault(f => f is not null);
            foreach (var m in members)
            {
                // A chat that was continued in another folder is in both. The reads end in any order, so the choice must not depend on it.
                if (all.TryGetValue(m.Id, out var other) && Rank(other).CompareTo(Rank(m)) >= 0) continue;
                all[m.Id] = m.Folder is null ? m with { Folder = folder } : m;
            }
        }
        return all;
    }

    static (DateTimeOffset, string) Rank(CliChat c) => (c.Updated ?? c.Created ?? default, c.MetaCursor?.Path.ToUpperInvariant() ?? "");

    internal static string Md5(string s) => Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(s)));

    static CliChat ReadMeta(string folder)
    {
        var id = Path.GetFileName(folder);
        var none = new CliChat(id, null, null, null, null, null);
        try
        {
            var f = new FileInfo(Path.Combine(folder, "meta.json"));
            if (!f.Exists || f.Length > 1_000_000) return none;
            using var s = new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var d = JsonDocument.Parse(s);
            var e = d.RootElement;
            string? Str(string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } x ? x : null;
            DateTimeOffset? Time(string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var ms) ? CursorJson.Time(ms) : null;
            return new(id, Str("cwd"), Str("title"), Time("createdAtMs"), Time("updatedAtMs"), new(f.FullName, f.Length, f.Length, "", 0, "", f.LastWriteTimeUtc.Ticks));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException || CursorJson.IsDamage(e)) { return none; }
    }

    /// <summary>
    /// The name of the project folder that Cursor makes from a path. Different paths can give the same name, so it is only
    /// compared with known paths and never turned back into one.
    /// </summary>
    public static string Slug(string path)
    {
        var sb = new StringBuilder(path.Length);
        foreach (char c in path)
            if (char.IsAsciiLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        return sb.ToString().TrimEnd('-');
    }
}
