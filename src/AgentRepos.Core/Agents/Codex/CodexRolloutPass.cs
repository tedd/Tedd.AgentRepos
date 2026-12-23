using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentRepos.Core.Model;

namespace AgentRepos.Core.Agents.Codex;

/// <summary>Counts and settings that must survive between two reads of one rollout file.</summary>
internal sealed class RolloutState
{
    /// <summary>Totals of the last token record: input, cached input, cache write, output.</summary>
    public long[] Total = new long[4];
    /// <summary>Use in <see cref="Day"/> so far.</summary>
    public long[] InDay = new long[4];
    public string Day = "";
    public long LastMs;
    public bool Seen, MetaRead, Paginated;
    public string Folder = "";
    /// <summary>File positions of commands without a result. The line is read again from there, so no command is stored here.</summary>
    public readonly SortedSet<long> Open = [];

    /// <summary>Some commands never get a result, for example when the user stops the agent. So only the newest ones are kept.</summary>
    public void Add(long start) { Open.Add(start); if (Open.Count > 64) Open.Remove(Open.Min); }

    public static RolloutState Parse(string? s)
    {
        var r = new RolloutState();
        // 15: from a version without the open commands
        if (s?.Split('\t') is not { Length: 15 or 16 } p) return r;
        long N(int i) => long.TryParse(p[i], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long v) ? v : 0;
        for (int i = 0; i < 4; i++) { r.Total[i] = N(i); r.InDay[i] = N(4 + i); }
        (r.Day, r.LastMs, r.Seen, r.MetaRead, r.Paginated, r.Folder) = (p[8], N(9), N(10) != 0, N(11) != 0, N(12) != 0, p[13]);
        if (p.Length == 16) foreach (var x in p[15].Split(' ')) if (long.TryParse(x, CultureInfo.InvariantCulture, out long start)) r.Open.Add(start);
        return r;
    }

    public override string ToString() => string.Join('\t', [.. Total, .. InDay, Day, LastMs, Seen ? 1 : 0, MetaRead ? 1 : 0, Paginated ? 1 : 0, Folder, "1", string.Join(' ', Open)]);
}

/// <summary>
/// Takes the token counts and the thread header from the lines of a rollout. When the history database does not have the thread,
/// it also takes the messages and tool calls, from new files ("item_completed") and from old ones ("user_message", "function_call").
/// </summary>
/// <param name="readAgain">Gives the lines at these positions once more.</param>
internal sealed partial class CodexRolloutPass(ThreadRow row, string storage, int part, bool items, RolloutState state, CodexSink sink, Action<IReadOnlyCollection<long>, CodexRollout.LineReader> readAgain)
{
    [GeneratedRegex(@"(?:[Ee]xit code:|exited with code|""exit_code"":)\s*(-?\d+)")] private static partial Regex ExitCode();

    /// <param name="IsOld">The call is from an earlier read, which has stored it.</param>
    sealed record Call(string Key, long Seq, string Script, string? Folder, DateTimeOffset? At, long Start, bool IsOld);
    readonly Dictionary<string, Call> _open = [];
    bool _restored, _restoring;

    public string? StartBranch { get; private set; }
    public string? Parent { get; private set; }

    public bool Wanted(ReadOnlySpan<byte> prefix)
    {
        if (Has(prefix, "token_count"u8) || !state.MetaRead && Has(prefix, "session_meta"u8)) return true;
        if (!items) return false;
        if (state.Paginated) return Has(prefix, "item_completed"u8);
        return Has(prefix, "item_completed"u8) || Has(prefix, "user_message"u8) || Has(prefix, "agent_message"u8) || Has(prefix, "turn_context"u8)
            || Has(prefix, "function_call"u8) || Has(prefix, "function_call_output"u8) || Has(prefix, "local_shell_call"u8) || Has(prefix, "patch_apply_end"u8);
    }

    static bool Has(ReadOnlySpan<byte> prefix, ReadOnlySpan<byte> type)
    {
        for (int at; (at = prefix.IndexOf(type)) >= 0; prefix = prefix[(at + type.Length)..])
            if (at >= 8 && prefix[..at].EndsWith("\"type\":\""u8) && at + type.Length < prefix.Length && prefix[at + type.Length] == '"') return true;
        return false;
    }

    public void Line(ReadOnlySpan<byte> line, long position)
    {
        try
        {
            if (items && Has(line[..Math.Min(256, line.Length)], "item_completed"u8)) { Item(line, position); return; }
            var r = new Utf8JsonReader(line);
            using var d = JsonDocument.ParseValue(ref r);
            var o = d.RootElement;
            var p = o.Get("payload");
            DateTimeOffset? at = o.Get("timestamp") is { ValueKind: JsonValueKind.String } t && t.TryGetDateTimeOffset(out var v) ? v : null;
            switch (o.Text("type"))
            {
                case not "response_item" when _restoring: break;
                case "session_meta" when !state.MetaRead: Meta(p); break;
                case "turn_context": if (p.Text("cwd") is { Length: > 0 } cwd) state.Folder = cwd; break;
                case "event_msg" when p.Text("type") == "token_count": Tokens(p.Get("info"), at); break;
                case "event_msg" when items: Event(p, at, position); break;
                case "response_item" when items: Response(p, at, position, position - line.Length - 1); break;
            }
        }
        catch (JsonException) { }
        catch (InvalidOperationException) { }
    }

    void Meta(JsonElement p)
    {
        // A file with inherited history has a second header, of the parent. Only the first one counts.
        state.MetaRead = true;
        state.Paginated = p.Text("history_mode") == "paginated";
        state.Folder = p.Text("cwd") ?? "";
        StartBranch = p.Get("git").Text("branch");
        Parent = p.Text("parent_thread_id");
    }

    // ---------- tokens ----------

    void Tokens(JsonElement info, DateTimeOffset? at)
    {
        if (info.ValueKind != JsonValueKind.Object || Counts(info.Get("total_token_usage")) is not { } total) return;
        var before = state.Total;
        if (!state.Seen)
        {
            // A subagent that got the history of its parent starts with the total of the parent.
            var last = Counts(info.Get("last_token_usage"));
            before = new long[4];
            if (last is not null) for (int i = 0; i < 4; i++) before[i] = Math.Max(0, total[i] - last[i]);
        }
        // The counter starts again at zero when a session is resumed. "tokens_used" of the thread forgets the use before that.
        else if (total[0] + total[3] < before[0] + before[3]) before = new long[4];
        var day = (at ?? CodexSink.Time(row.RecencyMs))?.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "";
        if (day != state.Day) { AddUsage(); state.Day = day; state.InDay = new long[4]; }
        for (int i = 0; i < 4; i++) state.InDay[i] += Math.Max(0, total[i] - before[i]);
        state.Total = total;
        state.Seen = true;
        state.LastMs = at?.ToUnixTimeMilliseconds() ?? state.LastMs;
    }

    static long[]? Counts(JsonElement u) =>
        u.Number("input_tokens") is { } input && u.Number("output_tokens") is { } output ? [input, u.Number("cached_input_tokens") ?? 0, u.Number("cache_write_input_tokens") ?? 0, output] : null;

    /// <summary>One record per day, so that the use of the last days is right for a thread that runs for months. The store keeps the highest value.</summary>
    public void AddUsage()
    {
        var u = state.InDay;
        if (u[0] + u[3] > 0)
            sink.Batch.Usage.Add(new($"{storage}|{state.Day}", row.Id, row.Model, CodexSink.Time(state.LastMs), Math.Max(0, u[0] - u[1] - u[2]), u[2], u[1], u[3]));
    }

    // ---------- items ----------

    ItemInfo Info(string key, long position, DateTimeOffset? start, DateTimeOffset? end) =>
        new(row.Id, key, ((long)part << CodexSync.PartShift) + position, start?.ToUnixTimeMilliseconds(), end?.ToUnixTimeMilliseconds(), true, true, false, row.Kind != ThreadKind.Main);

    void Item(ReadOnlySpan<byte> line, long position)
    {
        var r = new Utf8JsonReader(line, new() { MaxDepth = 256 });
        ReadOnlySpan<byte> item = default;
        string? turn = null;
        long? start = null, end = null;
        r.Read();
        while (r.Read() && r.TokenType == JsonTokenType.PropertyName)
        {
            if (!r.ValueTextEquals("payload"u8)) { r.Skip(); continue; }
            r.Read();
            if (r.TokenType != JsonTokenType.StartObject) { r.Skip(); continue; }
            while (r.Read() && r.TokenType == JsonTokenType.PropertyName)
            {
                if (r.ValueTextEquals("item"u8)) { r.Read(); int a = (int)r.TokenStartIndex; r.Skip(); item = line[a..(int)r.BytesConsumed]; }
                else if (r.ValueTextEquals("turn_id"u8)) { r.Read(); turn = r.TokenType == JsonTokenType.String ? r.GetString() : null; r.Skip(); }
                else if (r.ValueTextEquals("started_at_ms"u8)) { r.Read(); start = r.TokenType == JsonTokenType.Number && r.TryGetInt64(out long x) ? x : null; r.Skip(); }
                else if (r.ValueTextEquals("completed_at_ms"u8)) { r.Read(); end = r.TokenType == JsonTokenType.Number && r.TryGetInt64(out long x) ? x : null; r.Skip(); }
                else r.Skip();
            }
        }
        if (CodexItems.Find(item, "type"u8) is { } type)
            CodexItems.Read(Info(turn + "|" + CodexItems.Find(item, "id"u8), position, CodexSink.Time(start ?? end), CodexSink.Time(end)), System.Text.Encoding.UTF8.GetBytes(type), item, sink);
    }

    void Event(JsonElement p, DateTimeOffset? at, long position)
    {
        var i = Info("line|" + position, position, at, at);
        switch (p.Text("type"))
        {
            case "user_message":
                int images = new[] { "images", "local_images" }.Sum(n => p.Get(n) is { ValueKind: JsonValueKind.Array } a ? a.GetArrayLength() : 0);
                CodexItems.UserMessage(i, sink, p.Text("message"), images, fromApp: false);
                break;
            case "agent_message" when p.Text("message") is { } text && !string.IsNullOrWhiteSpace(text):
                sink.Message(row.Id, i.Key, i.Seq, MessageRole.Assistant, text.Trim(), i.StartMs);
                break;
            case "patch_apply_end" when p.Get("changes") is { ValueKind: JsonValueKind.Object } changes:
                var paths = new List<string>();
                foreach (var c in changes.EnumerateObject()) { paths.Add(c.Name); if (c.Value.Text("move_path") is { Length: > 0 } moved) paths.Add(moved); }
                if (paths.Count == 0) break;
                sink.Message(row.Id, i.Key, i.Seq, MessageRole.Tool, CodexText.OneLine("edit: " + paths[0]), i.StartMs);
                if (p.Get("success").ValueKind != JsonValueKind.False) foreach (var x in paths) sink.Touch(row.Id, x, PathUse.Edit, i.StartMs);
                break;
        }
    }

    /// <summary>
    /// The agent works while the app reads, so the result of a command often comes in a later read than the command. Then the command is read again.
    /// Only a result without a command needs this. So a sync without new results costs nothing.
    /// </summary>
    void Restore()
    {
        if (_restored) return;
        _restored = _restoring = true;
        long[] earlier = [.. state.Open.Except(_open.Values.Select(c => c.Start))];
        if (earlier.Length > 0) readAgain(earlier, Line);
        _restoring = false;
    }

    /// <param name="position">After the line. The keys of the records have it.</param>
    void Response(JsonElement p, DateTimeOffset? at, long position, long start)
    {
        var id = p.Text("call_id") ?? "";
        if (id.Length > 0 && p.Text("type") == "function_call_output" && !_open.ContainsKey(id)) Restore();
        switch (p.Text("type"))
        {
            case "function_call" when p.Text("name") is { } name:
                using (var a = Arguments(p.Text("arguments")))
                {
                    var o = a?.RootElement ?? default;
                    if (name is "shell" or "shell_command" or "exec_command" or "local_shell") Shell(o.Get("command") is { ValueKind: not JsonValueKind.Undefined } c ? c : o.Get("cmd"), o.Text("workdir"));
                    else if (!_restoring) sink.Message(row.Id, "line|" + position, Info("", position, at, at).Seq, MessageRole.Tool, name, at?.ToUnixTimeMilliseconds());
                }
                break;
            case "local_shell_call": Shell(p.Get("action").Get("command"), p.Get("action").Text("working_directory")); break;
            case "function_call_output" when _open.Remove(id, out var call):
                state.Open.Remove(call.Start);
                var output = p.Get("output") is { ValueKind: JsonValueKind.String } s ? s.GetString()! : p.Get("output").Text("content") ?? "";
                Finish(call, at, ExitCode().Match(output) is { Success: true } m ? m.Groups[1].Value == "0" : null, output);
                break;
        }

        void Shell(JsonElement command, string? folder)
        {
            var script = command.ValueKind switch
            {
                JsonValueKind.String => command.GetString()!,
                // ["bash", "-lc", "script"]
                JsonValueKind.Array when command.GetArrayLength() > 0 => command.EnumerateArray().Select(x => x.ToString()).ToList() is { Count: > 2 } l && l[1].StartsWith('-') ? l[^1] : string.Join(' ', command.EnumerateArray()),
                _ => ""
            };
            if (script.Length == 0) return;
            var i = Info("line|" + position, position, at, null);
            folder = string.IsNullOrEmpty(folder) ? state.Folder : folder;
            if (!_restoring)
            {
                sink.Message(row.Id, i.Key, i.Seq, MessageRole.Tool, CodexText.OneLine("shell: " + script), i.StartMs);
                sink.Touch(row.Id, folder, PathUse.WorkingFolder, i.StartMs);
            }
            if (id.Length == 0) return;
            _open[id] = new(i.Key, i.Seq, script, folder, at, start, _restoring);
            state.Add(start);
        }
    }

    static JsonDocument? Arguments(string? json)
    {
        try { return string.IsNullOrEmpty(json) ? null : JsonDocument.Parse(json); } catch (JsonException) { return null; }
    }

    void Finish(Call c, DateTimeOffset? end, bool? ok, string? output) => GitFacts.Add(sink.Batch, row.Id, c.Key, c.Script, c.Folder, c.At, end, ok, output);

    /// <summary>Calls whose output is not in the file yet.</summary>
    public void Complete()
    {
        foreach (var c in _open.Values) if (!c.IsOld) Finish(c, null, null, null);
        _open.Clear();
        AddUsage();
    }
}
