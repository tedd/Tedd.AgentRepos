using System.Buffers;
using System.Text.Json;
using AgentRepos.Core.Model;

namespace AgentRepos.Core.Agents.Codex;

/// <param name="Key">Turn id and item id. Unique in the conversation.</param>
/// <param name="IsText">False for items that the user cut off by editing an earlier message. Only their work counts, not their text.</param>
/// <param name="CountPaths">False when the item was counted before. The store adds counts.</param>
/// <param name="HasTranscript">The conversation has its own voice transcript.</param>
/// <param name="OfSubagent">The conversation was started by another agent, which also writes the "user" messages.</param>
internal readonly record struct ItemInfo(string Thread, string Key, long Seq, long? StartMs, long? EndMs, bool IsText, bool CountPaths, bool HasTranscript, bool OfSubagent);

/// <summary>
/// Turns one chat item into records. The same JSON is in the history database and in the rollout files.
/// Tool output is up to some megabytes per item, so it is decoded only when git has printed something in it.
/// </summary>
internal static class CodexItems
{
    static readonly JsonReaderOptions Options = new() { MaxDepth = 256 };
    static readonly SearchValues<byte> Hex = SearchValues.Create("0123456789abcdef"u8);

    /// <returns>False when the item still runs. It comes again when it is complete.</returns>
    public static bool Read(in ItemInfo i, ReadOnlySpan<byte> type, ReadOnlySpan<byte> json, CodexSink sink)
    {
        try
        {
            if (type.SequenceEqual("commandExecution"u8)) return Command(i, json, sink);
            if (type.SequenceEqual("fileChange"u8)) return FileChange(i, json, sink);
            if (!i.IsText) return true;
            if (type.SequenceEqual("agentMessage"u8)) Agent(i, json, sink);
            else if (type.SequenceEqual("userMessage"u8)) User(i, json, sink);
            else if (type.SequenceEqual("mcpToolCall"u8) || type.SequenceEqual("dynamicToolCall"u8)) Mcp(i, json, sink);
            else if (type.SequenceEqual("webSearch"u8)) Tool(i, sink, "web search", Find(json, "query"u8));
            else if (type.SequenceEqual("imageView"u8)) Tool(i, sink, "view image", Find(json, "path"u8));
            else if (type.SequenceEqual("imageGeneration"u8)) Tool(i, sink, "generate image", null);
            else if (type.SequenceEqual("functionCallOutput"u8)) Tool(i, sink, Find(json, "name"u8) ?? "tool", null);
            else if (type.SequenceEqual("subAgentActivity"u8)) SubAgent(i, json, sink);
            else if (type.SequenceEqual("collabAgentToolCall"u8)) Collab(i, json, sink);
            else if (type.SequenceEqual("plan"u8)) Assistant(i, sink, Find(json, "text"u8));
            else if (type.SequenceEqual("exitedReviewMode"u8)) Assistant(i, sink, Find(json, "review"u8));
            else if (type.SequenceEqual("contextCompaction"u8)) sink.Message(i.Thread, i.Key, i.Seq, MessageRole.Notice, "Codex compacted the context.", i.StartMs);
        }
        catch (JsonException) { }
        catch (InvalidOperationException) { }   // text that is not valid Unicode
        return true;
    }

    static bool Command(in ItemInfo i, ReadOnlySpan<byte> json, CodexSink sink)
    {
        var r = new Utf8JsonReader(json, Options);
        Utf8JsonReader output = default, wrapped = default;
        bool hasOutput = false, running = false, byUser = false;
        string? script = null, cwd = null;
        int actions = 0;
        bool? ok = null;
        if (!Start(ref r)) return true;
        while (r.Read() && r.TokenType == JsonTokenType.PropertyName)
        {
            if (r.ValueTextEquals("command"u8)) { r.Read(); wrapped = r; r.Skip(); }
            else if (r.ValueTextEquals("cwd"u8)) cwd = Next(ref r);
            else if (r.ValueTextEquals("source"u8)) { r.Read(); byUser = r.TokenType == JsonTokenType.String && r.ValueTextEquals("userShell"u8); r.Skip(); }
            else if (r.ValueTextEquals("status"u8))
            {
                r.Read();
                if (r.TokenType == JsonTokenType.String)
                {
                    running = r.ValueTextEquals("inProgress"u8);
                    ok ??= r.ValueTextEquals("completed"u8) ? true : running ? null : false;
                }
                r.Skip();
            }
            else if (r.ValueTextEquals("exitCode"u8)) { r.Read(); if (r.TokenType == JsonTokenType.Number && r.TryGetInt32(out int code)) ok = code == 0; r.Skip(); }
            else if (r.ValueTextEquals("aggregatedOutput"u8)) { r.Read(); if (r.TokenType == JsonTokenType.String) { output = r; hasOutput = true; } r.Skip(); }
            else if (r.ValueTextEquals("commandActions"u8))
            {
                r.Read();
                if (r.TokenType != JsonTokenType.StartArray) { r.Skip(); continue; }
                while (r.Read() && r.TokenType != JsonTokenType.EndArray)
                {
                    if (r.TokenType != JsonTokenType.StartObject) { r.Skip(); continue; }
                    actions++;
                    while (r.Read() && r.TokenType == JsonTokenType.PropertyName)
                        if (actions == 1 && r.ValueTextEquals("command"u8)) script = Next(ref r); else r.Skip();
                }
            }
            else r.Skip();
        }
        // One action holds the script without the shell around it. Several actions are only a summary.
        if (actions != 1 || string.IsNullOrEmpty(script)) script = wrapped.TokenType == JsonTokenType.String ? CodexText.Script(wrapped.GetString()!) : null;
        if (string.IsNullOrWhiteSpace(script)) return !running;
        script = CodexText.WithoutLogins(script);
        if (i.IsText) Tool(i, sink, "shell", script);
        if (i.CountPaths && !running) sink.Touch(i.Thread, cwd, PathUse.WorkingFolder, i.StartMs);
        // A command that the user typed is not the work of the agent.
        bool printed = hasOutput && HasGitText(output.ValueSpan);
        if (!byUser && (printed || GitCommandParser.MayContain(script)))
        {
            string? text = null;
            try { if (printed) text = output.GetString(); } catch (InvalidOperationException) { }
            GitFacts.Add(sink.Batch, i.Thread, i.Key, script, cwd, CodexSink.Time(i.StartMs), running ? null : CodexSink.Time(i.EndMs), running ? null : ok, text);
        }
        return !running;
    }

    /// <summary>A cheap test on the JSON text for the lines that <see cref="GitOutputParser"/> knows.</summary>
    internal static bool HasGitText(ReadOnlySpan<byte> s)
    {
        // Without the quote, because JSON can have it as an escape.
        if (s.IndexOf("Preparing worktree ("u8) >= 0 || s.IndexOf("Switched to a new branch "u8) >= 0) return true;
        for (int at; (at = s.IndexOf("] "u8)) >= 0; s = s[(at + 2)..])
        {
            // "[branch 1a2b3c4] "
            int h = at;
            while (h > 0 && Hex.Contains(s[h - 1])) h--;
            if (at - h is >= 7 and <= 40 && h > 0 && s[h - 1] == ' ') return true;
        }
        return false;
    }

    static bool FileChange(in ItemInfo i, ReadOnlySpan<byte> json, CodexSink sink)
    {
        var r = new Utf8JsonReader(json, Options);
        var paths = new List<string>();
        int files = 0;
        bool completed = false, running = false;
        if (!Start(ref r)) return true;
        while (r.Read() && r.TokenType == JsonTokenType.PropertyName)
        {
            if (r.ValueTextEquals("status"u8))
            {
                r.Read();
                if (r.TokenType == JsonTokenType.String) { completed = r.ValueTextEquals("completed"u8); running = r.ValueTextEquals("inProgress"u8); }
                r.Skip();
            }
            else if (r.ValueTextEquals("changes"u8))
            {
                r.Read();
                if (r.TokenType != JsonTokenType.StartArray) { r.Skip(); continue; }
                while (r.Read() && r.TokenType != JsonTokenType.EndArray)
                {
                    if (r.TokenType != JsonTokenType.StartObject) { r.Skip(); continue; }
                    files++;
                    while (r.Read() && r.TokenType == JsonTokenType.PropertyName)
                    {
                        if (r.ValueTextEquals("path"u8)) { if (Next(ref r) is { Length: > 0 } p) paths.Add(p); }
                        else if (r.ValueTextEquals("kind"u8))
                        {
                            r.Read();
                            if (r.TokenType != JsonTokenType.StartObject) { r.Skip(); continue; }
                            while (r.Read() && r.TokenType == JsonTokenType.PropertyName)
                                if (r.ValueTextEquals("move_path"u8)) { if (Next(ref r) is { Length: > 0 } p) paths.Add(p); } else r.Skip();
                        }
                        else r.Skip();
                    }
                }
            }
            else r.Skip();
        }
        if (paths.Count == 0) return !running;
        if (i.IsText) Tool(i, sink, "edit", files > 1 ? $"{paths[0]} (+{files - 1} more)" : paths[0]);
        if (completed && i.CountPaths) foreach (var p in paths) sink.Touch(i.Thread, p, PathUse.Edit, i.EndMs ?? i.StartMs);
        return !running;
    }

    static void Agent(in ItemInfo i, ReadOnlySpan<byte> json, CodexSink sink)
    {
        var r = new Utf8JsonReader(json, Options);
        string? text = null;
        if (!Start(ref r)) return;
        while (r.Read() && r.TokenType == JsonTokenType.PropertyName)
        {
            if (r.ValueTextEquals("text"u8)) text = Next(ref r);
            else if (r.ValueTextEquals("questions"u8))
            {
                r.Read();
                if (r.TokenType != JsonTokenType.StartArray) { r.Skip(); continue; }
                using var d = JsonDocument.ParseValue(ref r);
                foreach (var q in d.RootElement.EnumerateArray())
                {
                    if (q.Text("title") is not { Length: > 0 } title) continue;
                    if (text?.Contains(title, StringComparison.Ordinal) != true) text += (string.IsNullOrEmpty(text) ? "" : "\n\n") + title;
                    if (q.Get("options") is { ValueKind: JsonValueKind.Array } o)
                        foreach (var x in o.EnumerateArray()) if (x.ValueKind == JsonValueKind.String) text += "\n- " + x.GetString();
                }
            }
            else r.Skip();
        }
        Assistant(i, sink, text);
    }

    static void User(in ItemInfo i, ReadOnlySpan<byte> json, CodexSink sink)
    {
        var r = new Utf8JsonReader(json, Options);
        string? text = null;
        int attached = 0;
        bool fromApp = false;
        if (!Start(ref r)) return;
        while (r.Read() && r.TokenType == JsonTokenType.PropertyName)
        {
            if (r.ValueTextEquals("clientId"u8)) { fromApp = Next(ref r) is { Length: > 0 }; continue; }
            if (!r.ValueTextEquals("content"u8)) { r.Skip(); continue; }
            r.Read();
            if (r.TokenType != JsonTokenType.StartArray) { r.Skip(); continue; }
            while (r.Read() && r.TokenType != JsonTokenType.EndArray)
            {
                if (r.TokenType != JsonTokenType.StartObject) { r.Skip(); continue; }
                string? part = null;
                while (r.Read() && r.TokenType == JsonTokenType.PropertyName)
                    if (r.ValueTextEquals("text"u8)) part = Next(ref r); else r.Skip();
                if (part is null) attached++;
                else if (part.Length > 0) text = text is null ? part : text + "\n\n" + part;
            }
        }
        UserMessage(i, sink, text, attached, fromApp);
    }

    /// <param name="fromApp">The message has the id of a program in which a person types. Messages of a parent agent have none.</param>
    public static void UserMessage(in ItemInfo i, CodexSink sink, string? text, int attached, bool fromApp)
    {
        var t = CodexText.Parse(text ?? "", i.HasTranscript);
        if (i.OfSubagent && !fromApp && t.User is not null) t = new(null, "Message from the parent agent: " + t.User);
        if (t.Notice is not null) sink.Message(i.Thread, i.Key + "|n", i.Seq, MessageRole.Notice, t.Notice, i.StartMs);
        if (t.User is not null) sink.Message(i.Thread, i.Key, i.Seq, MessageRole.User, t.User, i.StartMs);
        else if (t.Notice is null && attached > 0) sink.Message(i.Thread, i.Key + "|n", i.Seq, MessageRole.Notice, CodexText.OnlyAttachment, i.StartMs);
    }

    static void Mcp(in ItemInfo i, ReadOnlySpan<byte> json, CodexSink sink)
    {
        var r = new Utf8JsonReader(json, Options);
        string? server = null, tool = null, argument = null;
        if (!Start(ref r)) return;
        while (r.Read() && r.TokenType == JsonTokenType.PropertyName)
        {
            if (r.ValueTextEquals("server"u8) || r.ValueTextEquals("namespace"u8)) server = Next(ref r);
            else if (r.ValueTextEquals("tool"u8)) tool = Next(ref r);
            else if (r.ValueTextEquals("arguments"u8))
            {
                r.Read();
                if (r.TokenType is not (JsonTokenType.StartObject or JsonTokenType.StartArray)) { r.Skip(); continue; }
                int depth = r.CurrentDepth;
                while (r.Read() && r.CurrentDepth > depth)
                    if (argument is null && r.TokenType == JsonTokenType.String && r.ValueSpan.Length > 0) argument = r.GetString();
            }
            else r.Skip();
        }
        if (tool is not null) Tool(i, sink, server is null ? tool : server + "." + tool, argument);
    }

    /// <summary>"interacted" and "completed" come after every message between two agents and say nothing.</summary>
    static void SubAgent(in ItemInfo i, ReadOnlySpan<byte> json, CodexSink sink)
    {
        if (Find(json, "kind"u8) is { } kind and ("started" or "interrupted")) Tool(i, sink, "subagent " + kind, Find(json, "agentPath"u8));
    }

    static void Collab(in ItemInfo i, ReadOnlySpan<byte> json, CodexSink sink)
    {
        if (Find(json, "tool"u8) is { } tool && tool != "wait") Tool(i, sink, "subagent " + tool, Find(json, "prompt"u8));
    }

    static void Assistant(in ItemInfo i, CodexSink sink, string? text)
    {
        if (!string.IsNullOrWhiteSpace(text)) sink.Message(i.Thread, i.Key, i.Seq, MessageRole.Assistant, text.Trim(), i.StartMs);
    }

    static void Tool(in ItemInfo i, CodexSink sink, string name, string? argument) =>
        sink.Message(i.Thread, i.Key, i.Seq, MessageRole.Tool, string.IsNullOrWhiteSpace(argument) ? name : CodexText.OneLine(name + ": " + CodexText.WithoutLogins(argument), 200), i.StartMs);

    static bool Start(ref Utf8JsonReader r) => r.Read() && r.TokenType == JsonTokenType.StartObject;

    /// <summary>Moves to the value and past it. Null when the value is not a string.</summary>
    static string? Next(ref Utf8JsonReader r)
    {
        r.Read();
        if (r.TokenType == JsonTokenType.String) return r.GetString();
        r.Skip();
        return null;
    }

    /// <summary>A string property of the top level.</summary>
    public static string? Find(ReadOnlySpan<byte> json, ReadOnlySpan<byte> name)
    {
        var r = new Utf8JsonReader(json, Options);
        if (!Start(ref r)) return null;
        while (r.Read() && r.TokenType == JsonTokenType.PropertyName)
            if (r.ValueTextEquals(name)) return Next(ref r); else r.Skip();
        return null;
    }
}
