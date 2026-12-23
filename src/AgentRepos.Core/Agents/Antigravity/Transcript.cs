using System.Buffers;
using System.Text.Json;

namespace AgentRepos.Core.Agents.Antigravity;

/// <summary>
/// Antigravity empties the oldest steps of long conversations: tool arguments and output are then gone from the database
/// (status "cleared"). They survive in the transcript files. A transcript line has no call id, so the caller connects
/// a call to its result by the order of the steps and the tool name.
/// </summary>
sealed class Transcript
{
    public sealed record Call(string Name, ToolArgs Args);
    /// <param name="Output">Only when git or GitHub names something in it.</param>
    public sealed record Result(string? Output, int? ExitCode, bool Failed);

    readonly Dictionary<int, List<Call>> _calls = [];
    readonly Dictionary<int, Result> _results = [];

    public IReadOnlyList<Call>? Calls(int step) => _calls.GetValueOrDefault(step);
    public Result? ResultOf(int step) => _results.GetValueOrDefault(step);

    /// <param name="wanted">Cleared steps. Steps that are found are removed.</param>
    public static Transcript Load(IEnumerable<string> logFolders, HashSet<int> wanted, CancellationToken ct)
    {
        var t = new Transcript();
        // The first file has the full text, but does not always exist. In the second, long values are cut.
        foreach (var name in (string[])["transcript_full.jsonl", "transcript.jsonl"])
            foreach (var folder in logFolders)
            {
                if (wanted.Count == 0) return t;
                var path = Path.Combine(folder, name);
                if (!File.Exists(path)) continue;
                try { ReadLines(path, line => t.Add(line, wanted), ct); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        return t;
    }

    void Add(ReadOnlySpan<byte> line, HashSet<int> wanted)
    {
        try
        {
            var r = new Utf8JsonReader(line);
            if (!r.Read() || r.TokenType != JsonTokenType.StartObject) return;
            int step = -1;
            List<Call>? calls = null;
            string? output = null;
            int? exit = null;
            bool failed = false;
            while (r.Read() && r.TokenType == JsonTokenType.PropertyName)
            {
                if (r.ValueTextEquals("step_index"u8))
                {
                    r.Read();
                    if (!r.TryGetInt32(out step) || !wanted.Contains(step)) return;
                }
                else if (r.ValueTextEquals("status"u8)) { r.Read(); failed = !r.ValueTextEquals("DONE"u8); }
                else if (r.ValueTextEquals("exit_code"u8)) { r.Read(); if (r.TokenType == JsonTokenType.Number && r.TryGetInt32(out int n)) exit = n; else r.Skip(); }
                else if (r.ValueTextEquals("content"u8))
                {
                    r.Read();
                    if (r.TokenType != JsonTokenType.String) { r.Skip(); continue; }
                    exit ??= ToolOutput.ExitCode(r.ValueSpan);
                    if (ToolOutput.HasGitFact(r.ValueSpan) || r.ValueSpan.IndexOf("/pull/"u8) >= 0) output = r.GetString();
                }
                else if (r.ValueTextEquals("tool_calls"u8)) { r.Read(); calls = ReadCalls(ref r); }
                else { r.Read(); r.Skip(); }
            }
            if (step < 0 || !wanted.Remove(step)) return;
            if (calls is { Count: > 0 }) _calls[step] = calls;
            _results[step] = new(output, exit, failed);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { } // a damaged or half-written line
    }

    static List<Call>? ReadCalls(ref Utf8JsonReader r)
    {
        if (r.TokenType != JsonTokenType.StartArray) { r.Skip(); return null; }
        var l = new List<Call>();
        while (r.Read() && r.TokenType != JsonTokenType.EndArray)
        {
            if (r.TokenType != JsonTokenType.StartObject) { r.Skip(); continue; }
            string? name = null;
            var args = ToolArgs.None;
            while (r.Read() && r.TokenType == JsonTokenType.PropertyName)
            {
                bool isName = r.ValueTextEquals("name"u8), isArgs = r.ValueTextEquals("args"u8);
                r.Read();
                if (isName && r.TokenType == JsonTokenType.String) name = r.GetString();
                else if (isArgs && r.TokenType == JsonTokenType.StartObject) args = ToolArgs.Read(ref r);
                else r.Skip();
            }
            if (name is not null) l.Add(new(name, args));
        }
        return l;
    }

    delegate void LineHandler(ReadOnlySpan<byte> line);

    /// <summary>Splits a file into lines without loading it. These files have up to 40 MB.</summary>
    static void ReadLines(string path, LineHandler handle, CancellationToken ct)
    {
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
        var buffer = ArrayPool<byte>.Shared.Rent(1 << 17);
        int used = 0;
        try
        {
            for (int n; (n = f.Read(buffer, used, buffer.Length - used)) > 0;)
            {
                ct.ThrowIfCancellationRequested();
                used += n;
                int start = 0;
                for (int i; (i = buffer.AsSpan(start, used - start).IndexOf((byte)'\n')) >= 0; start += i + 1) handle(buffer.AsSpan(start, i));
                used -= start;
                if (start > 0) buffer.AsSpan(start, used).CopyTo(buffer);
                else if (used == buffer.Length)
                {
                    var larger = ArrayPool<byte>.Shared.Rent(buffer.Length * 2);
                    buffer.AsSpan(0, used).CopyTo(larger);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = larger;
                }
            }
            if (used > 0) handle(buffer.AsSpan(0, used));
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
}
