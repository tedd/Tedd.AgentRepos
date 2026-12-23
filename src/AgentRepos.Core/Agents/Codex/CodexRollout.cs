using System.Buffers;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using AgentRepos.Core.Model;

namespace AgentRepos.Core.Agents.Codex;

/// <summary>
/// Reads the lines of one rollout file, plain or Zstandard, from a stored position. Files have up to 9 GB and lines up to many megabytes,
/// so the start of a line decides whether the line is kept at all. Positions count uncompressed bytes, so they stay valid when Codex compresses the file.
/// </summary>
internal sealed class CodexRollout : IDisposable
{
    const int PrefixLength = 256, HeadMax = 4096, MaxLine = 32 << 20;
    public delegate bool LineFilter(ReadOnlySpan<byte> prefix);
    /// <param name="position">After the line.</param>
    public delegate void LineReader(ReadOnlySpan<byte> line, long position);

    readonly Stream _s;
    readonly CancellationToken _ct;
    byte[] _buf = ArrayPool<byte>.Shared.Rent(1 << 20);
    int _start, _scan, _end;
    long _base;
    bool _skipping;

    /// <summary>Position after the last complete line. A line without a line end is still being written.</summary>
    public long Position { get; private set; }
    public int HeadLength { get; private set; }
    public string HeadHash { get; private set; } = "";
    /// <summary>The file is not the one that the cursor describes. It is read from the start.</summary>
    public bool Rewritten { get; private set; }

    CodexRollout(string file, CancellationToken ct)
    {
        _ct = ct;
        Stream f = Share(file, FileOptions.SequentialScan);
        _s = file.EndsWith(".zst", StringComparison.OrdinalIgnoreCase) ? new ZstandardStream(new BufferedStream(f, 1 << 18), CompressionMode.Decompress) : f;
    }

    static FileStream Share(string file, FileOptions options = FileOptions.None) => new(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, options);

    /// <summary>The database always names the plain file. After a week without use Codex compresses it.</summary>
    public static string? Find(string plainPath) => plainPath.Length == 0 ? null : File.Exists(plainPath) ? plainPath : File.Exists(plainPath + ".zst") ? plainPath + ".zst" : null;

    public static CodexRollout Open(string file, FileCursor? cursor, CancellationToken ct)
    {
        var r = new CodexRollout(file, ct);
        try
        {
            if (r.Begin(cursor)) return r;
            r.Dispose();
            r = new CodexRollout(file, ct);
            r.Begin(null);
            r.Rewritten = true;
            return r;
        }
        catch { r.Dispose(); throw; }
    }

    /// <returns>False when the file is shorter than the cursor or starts in another way.</returns>
    bool Begin(FileCursor? cursor)
    {
        while (_end < HeadMax && Fill()) { }
        if (cursor is { Offset: > 0 })
        {
            if (cursor.HeadLength > _end || cursor.HeadLength > 0 && Hash(cursor.HeadLength) != cursor.HeadHash) return false;
            (HeadLength, HeadHash) = (cursor.HeadLength, cursor.HeadHash);
            return MoveTo(cursor.Offset);
        }
        HeadLength = Math.Min(_end, HeadMax);
        HeadHash = Hash(HeadLength);
        return true;
    }

    /// <summary>Goes forward to the start of a line. False when the file is shorter.</summary>
    bool MoveTo(long position)
    {
        if (_s.CanSeek)
        {
            if (_s.Length < position) return false;
            _s.Seek(position, SeekOrigin.Begin);
            (_base, _start, _scan, _end) = (position, 0, 0, 0);
        }
        else
        {
            while (_base + _end < position) { _base += _end; _end = 0; if (!Fill()) return false; }
            _start = _scan = (int)(position - _base);
        }
        _skipping = false;
        Position = position;
        return true;
    }

    /// <summary>Reads single lines once more.</summary>
    /// <param name="starts">In ascending order, because a packed file can only be read forward.</param>
    public static void ReadAgain(string file, IReadOnlyCollection<long> starts, LineReader use, CancellationToken ct)
    {
        using var r = new CodexRollout(file, ct);
        foreach (var at in starts) if (r.MoveTo(at) && r.Next(static _ => true, out var line)) use(line, r.Position);
    }

    string Hash(int length) => Convert.ToHexString(SHA256.HashData(_buf.AsSpan(0, length)), 0, 12);

    bool Fill()
    {
        _ct.ThrowIfCancellationRequested();
        int n;
        // A damaged archive ends the file. What was read before is valid.
        try { n = _s.Read(_buf, _end, _buf.Length - _end); } catch (InvalidDataException) { n = 0; }
        _end += n;
        return n > 0;
    }

    /// <summary>The next complete line that the filter accepts. The span is valid until the next call.</summary>
    public bool Next(LineFilter filter, out ReadOnlySpan<byte> line)
    {
        while (true)
        {
            int nl = _buf.AsSpan(_scan, _end - _scan).IndexOf((byte)'\n');
            if (nl >= 0)
            {
                int from = _start, to = _scan + nl;
                bool skip = _skipping;
                _start = _scan = to + 1;
                _skipping = false;
                Position = _base + _start;
                if (skip || to == from || !filter(_buf.AsSpan(from, Math.Min(to - from, PrefixLength)))) continue;
                line = _buf.AsSpan(from, to - from);
                return true;
            }
            _scan = _end;
            int length = _end - _start;
            if (!_skipping && length >= PrefixLength && (length > MaxLine || !filter(_buf.AsSpan(_start, PrefixLength)))) _skipping = true;
            if (_skipping) { _base += _end; _start = _scan = _end = 0; }
            else if (_start > 0)
            {
                _buf.AsSpan(_start, length).CopyTo(_buf);
                _base += _start;
                (_start, _scan, _end) = (0, length, length);
            }
            else if (_end == _buf.Length)
            {
                var larger = ArrayPool<byte>.Shared.Rent(_buf.Length * 2);
                _buf.AsSpan(0, _end).CopyTo(larger);
                ArrayPool<byte>.Shared.Return(_buf);
                _buf = larger;
            }
            if (!Fill()) { line = default; return false; }
        }
    }

    public void Dispose()
    {
        _s.Dispose();
        if (_buf.Length == 0) return;
        ArrayPool<byte>.Shared.Return(_buf);
        _buf = [];
    }

    /// <summary>Reads "history_base" from the first line: the part of an older file that this file continues.</summary>
    public static (string Storage, long Limit)? HistoryBase(string file, CancellationToken ct)
    {
        using var r = Open(file, null, ct);
        if (!r.Next(static _ => true, out var line)) return null;
        try
        {
            var reader = new Utf8JsonReader(line);
            using var d = JsonDocument.ParseValue(ref reader);
            var b = d.RootElement.Get("payload").Get("history_base");
            return b.Text("thread_id") is { Length: > 0 } id && b.Number("end_ordinal_exclusive") is { } end ? (id, end) : null;
        }
        catch (JsonException) { return null; }
    }

    // ---------- the end of a file that is in use ----------

    /// <summary>The last complete snapshot of the rate limits. The time of the file says nothing about the age of the snapshot.</summary>
    public static (DateTimeOffset At, JsonElement Limits)? LastRateLimits(string path)
    {
        var buf = Tail(path, 256 * 1024, out bool whole);
        int limit = buf.Length;
        while (true)
        {
            int i = buf.AsSpan(0, limit).LastIndexOf("\"type\":\"token_count\""u8);
            if (i < 0) return null;
            int start = buf.AsSpan(0, i).LastIndexOf((byte)'\n') + 1;
            int nl = buf.AsSpan(i).IndexOf((byte)'\n');
            if ((start > 0 || whole) && nl > 0)
                try
                {
                    using var d = JsonDocument.Parse(buf.AsMemory(start, i + nl - start));
                    var rl = d.RootElement.Get("payload").Get("rate_limits");
                    // Records of the limit "premium" have no window.
                    if ((rl.Get("primary").ValueKind == JsonValueKind.Object || rl.Get("secondary").ValueKind == JsonValueKind.Object)
                        && d.RootElement.Get("timestamp") is { ValueKind: JsonValueKind.String } t && t.TryGetDateTimeOffset(out var at))
                        return (at, rl.Clone());
                }
                catch (JsonException) { }
            limit = i;
        }
    }

    /// <summary>True when the last turn has no end. The end is the last thing that a turn writes, so without any mark a long turn runs.</summary>
    public static bool IsTurnOpen(string path)
    {
        var buf = Tail(path, 256 * 1024, out bool whole);
        int start = Last("task_started"u8), end = Math.Max(Last("task_complete"u8), Last("turn_aborted"u8));
        return start < 0 && end < 0 ? !whole : start > end;

        // Quotes in a chat text are escaped, so the same words in a chat text do not match.
        int Last(ReadOnlySpan<byte> type)
        {
            Span<byte> mark = stackalloc byte[64];
            "\"payload\":{\"type\":\""u8.CopyTo(mark);
            type.CopyTo(mark[19..]);
            mark[19 + type.Length] = (byte)'"';
            return buf.AsSpan().LastIndexOf(mark[..(20 + type.Length)]);
        }
    }

    static byte[] Tail(string path, int max, out bool whole)
    {
        using var fs = Share(path);
        int len = (int)Math.Min(fs.Length, max);
        whole = len == fs.Length;
        fs.Seek(-len, SeekOrigin.End);
        var buf = new byte[len];
        fs.ReadExactly(buf);
        return buf;
    }
}
