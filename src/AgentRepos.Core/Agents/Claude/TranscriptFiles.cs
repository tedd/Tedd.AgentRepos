using System.Buffers;
using System.IO.Enumeration;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace AgentRepos.Core.Agents.Claude;

/// <param name="SourceId">File name without extension: the session id, or "agent-" and the agent id.</param>
/// <param name="SessionId">The main conversation, for agents the name of the parent folder.</param>
/// <param name="RunId">Workflow run that started the agent.</param>
sealed record TranscriptFile(string Path, string SourceId, string SessionId, bool IsMain, string? RunId, long Length, long WriteTicks, long CreatedMs);

/// <summary>
/// Finds transcripts by an allow-list of names and depths:
/// slug/session.jsonl, slug/session/subagents/agent-x.jsonl and slug/session/subagents/workflows/run/agent-x.jsonl.
/// Everything else below the folder (tool results, caches, notes) is never opened.
/// </summary>
static class TranscriptFiles
{
    const string Agents = "subagents", Workflows = "workflows", Extension = ".jsonl";
    static readonly EnumerationOptions Options = new() { AttributesToSkip = 0, IgnoreInaccessible = true, RecurseSubdirectories = false };

    internal readonly record struct Entry(string Name, bool IsFolder, long Length, long WriteTicks, long CreatedMs);

    /// <summary>Lists one folder. Size and times come from the folder entry, so no file is opened.</summary>
    internal static List<Entry> List(string folder, string extension)
    {
        try
        {
            return [.. new FileSystemEnumerable<Entry>(folder, (ref FileSystemEntry e) =>
                new(e.FileName.ToString(), e.IsDirectory, e.IsDirectory ? 0 : e.Length, e.LastWriteTimeUtc.UtcTicks, e.CreationTimeUtc.ToUnixTimeMilliseconds()), Options)
            { ShouldIncludePredicate = (ref FileSystemEntry e) => e.IsDirectory || e.FileName.EndsWith(extension, StringComparison.OrdinalIgnoreCase) }];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>All transcripts in a folder below the root, or in the root.</summary>
    public static List<TranscriptFile> Walk(string root, string folder)
    {
        var found = new List<TranscriptFile>();
        if (Parts(root, folder) is not { } p) return found;
        if (p.Length == 0) { foreach (var e in List(root, Extension)) if (e.IsFolder) Slug(Path.Join(root, e.Name), found); }
        else if (p.Length == 1) Slug(Path.Join(root, p[0]), found);
        else if (IsSession(p[1]) && (p.Length == 2 || Is(p[2], Agents))) Session(Path.Join(root, p[0], p[1]), p[1], found);
        return found;
    }

    /// <summary>Null when the path is not a transcript or does not exist.</summary>
    public static TranscriptFile? FromPath(string root, string path)
    {
        if (!path.EndsWith(Extension, StringComparison.OrdinalIgnoreCase) || Parts(root, path) is not { Length: >= 2 } p) return null;
        var name = p[^1][..^Extension.Length];
        bool main = p.Length == 2 && IsSession(name);
        bool agent = IsAgent(p[^1]) && p.Length >= 4 && IsSession(p[1]) && Is(p[2], Agents) && (p.Length == 4 || p.Length == 6 && Is(p[3], Workflows));
        if (!main && !agent) return null;
        try
        {
            var f = new FileInfo(Path.Join(root, string.Join(Path.DirectorySeparatorChar, p)));
            return f.Exists ? new(f.FullName, name, main ? name : p[1], main, p.Length == 6 ? p[4] : null, f.Length, f.LastWriteTimeUtc.Ticks, new DateTimeOffset(f.CreationTimeUtc).ToUnixTimeMilliseconds()) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    static void Slug(string folder, List<TranscriptFile> found)
    {
        foreach (var e in List(folder, Extension))
            if (e.IsFolder) { if (IsSession(e.Name)) Session(Path.Join(folder, e.Name), e.Name, found); }
            else if (IsSession(e.Name.AsSpan()[..^Extension.Length])) { var id = e.Name[..^Extension.Length]; found.Add(new(Path.Join(folder, e.Name), id, id, true, null, e.Length, e.WriteTicks, e.CreatedMs)); }
    }

    static void Session(string folder, string session, List<TranscriptFile> found)
    {
        folder = Path.Join(folder, Agents);
        if (!Directory.Exists(folder)) return;
        AgentFiles(folder, null);
        var runs = Path.Join(folder, Workflows);
        if (Directory.Exists(runs)) foreach (var run in List(runs, Extension)) if (run.IsFolder) AgentFiles(Path.Join(runs, run.Name), run.Name);

        void AgentFiles(string f, string? run)
        {
            foreach (var e in List(f, Extension))
                if (!e.IsFolder && IsAgent(e.Name)) found.Add(new(Path.Join(f, e.Name), e.Name[..^Extension.Length], session, false, run, e.Length, e.WriteTicks, e.CreatedMs));
        }
    }

    /// <summary>Path parts below the root. Null when the path is somewhere else.</summary>
    static string[]? Parts(string root, string path)
    {
        path = path.Replace('/', '\\').TrimEnd('\\');
        root = root.Replace('/', '\\').TrimEnd('\\');
        if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase) || path.Length > root.Length && path[root.Length] != '\\') return null;
        return path[root.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
    }

    static bool IsSession(ReadOnlySpan<char> name) => name.Length == 36 && Guid.TryParseExact(name, "D", out _);
    static bool IsAgent(string file) => file.StartsWith("agent-", StringComparison.OrdinalIgnoreCase) && file.Length > 6 + Extension.Length;
    static bool Is(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Tells if a path still has the file that was read before.</summary>
static partial class FileIdentity
{
    public const int HeadLength = 4096;

    [StructLayout(LayoutKind.Sequential)]
    struct Info { public uint Attributes, C0, C1, A0, A1, W0, W1, Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow; }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandle(SafeFileHandle file, out Info info);

    /// <summary>Volume serial and file id. Never empty, because an empty id marks a cursor that is no longer valid.</summary>
    public static string Id(SafeFileHandle file) =>
        GetFileInformationByHandle(file, out var i) ? $"{i.Volume:x8}-{(ulong)i.IndexHigh << 32 | i.IndexLow:x16}" : "unknown";

    public static string HeadHash(SafeFileHandle file, int length)
    {
        Span<byte> head = stackalloc byte[HeadLength];
        int have = 0;
        while (have < length && RandomAccess.Read(file, head[have..length], have) is var got and > 0) have += got;
        return Convert.ToHexStringLower(SHA256.HashData(head[..have]).AsSpan(0, 16));
    }
}

static class JsonLines
{
    /// <summary>Gets the file position of the line and the line without its end. The span is valid only during the call. False stops the reading.</summary>
    public delegate bool LineHandler(long start, ReadOnlySpan<byte> line);

    /// <summary>A longer line is damage. It is skipped, so that the buffer does not grow without limit.</summary>
    const int MaxLine = 1 << 27;

    /// <summary>Reads complete lines. A last line without a line end stays unread. Returns the position after the last line.</summary>
    public static long Read(SafeFileHandle file, long offset, long limit, LineHandler onLine, CancellationToken ct)
    {
        byte[] buf = ArrayPool<byte>.Shared.Rent(1 << 20);
        int have = 0; long at = offset, done = offset; bool skipping = false;        // at = file position of buf[0]
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (have == buf.Length)
                {
                    if (buf.Length >= MaxLine) { skipping = true; at += have; have = 0; }
                    else { var nb = ArrayPool<byte>.Shared.Rent(buf.Length * 2); buf.AsSpan(0, have).CopyTo(nb); ArrayPool<byte>.Shared.Return(buf); buf = nb; }
                }
                int want = (int)Math.Min(buf.Length - have, limit - (at + have));
                int got = want <= 0 ? 0 : RandomAccess.Read(file, buf.AsSpan(have, want), at + have);
                if (got == 0) return done;
                int scan = have, start = 0;
                have += got;
                while (true)
                {
                    int nl = buf.AsSpan(scan, have - scan).IndexOf((byte)'\n');
                    if (nl < 0) break;
                    int e = scan + nl;
                    var line = buf.AsSpan(start, e - start);
                    long lineAt = at + start;
                    start = scan = e + 1;
                    done = at + start;
                    if (skipping) skipping = false;
                    else if (line.Length > 1 && !onLine(lineAt, line)) return done;
                }
                buf.AsSpan(start, have - start).CopyTo(buf);
                have -= start; at += start;
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buf); }
    }
}
