using System.Text;
using System.Text.Json;

namespace AgentRepos.Core.Agents.Claude;

enum LineType : byte { Other, User, Assistant, HostRow, CustomTitle, AiTitle, AgentName, Relocated, WorktreeState, PrLink }

/// <summary>Position of a JSON value in the line. Large values are looked at only when they are needed.</summary>
readonly record struct Slice(int Start, int End)
{
    public bool IsEmpty => End <= Start;
    public ReadOnlySpan<byte> Of(ReadOnlySpan<byte> line) => line[Start..End];
}

enum BlockType : byte { Other, Text, Image, ToolUse, ToolResult }

struct TokenCount { public long Input, CacheWrite, CacheRead, Output; }

/// <summary>One block of message.content.</summary>
struct ContentBlock
{
    public BlockType Type;
    public string? Id, Name;
    public bool IsError;
    public Slice Text, Input, Content;
}

struct TranscriptLine
{
    public LineType Type;
    /// <summary>The line has the session id of its own file. Copied history of a fork can have another one.</summary>
    public bool IsOwn;
    public bool IsVirtual, IsMeta, IsCompactSummary, IsApiError;
    /// <summary>Unix ms, 0 when unknown.</summary>
    public long At;
    public string? Uuid, Cwd, GitBranch, Origin, RanBy;
    /// <summary>The title or folder of a metadata record.</summary>
    public string? Value;
    public string? Url, Repository;
    public int Number;
    public string? MessageId, Model;
    public bool HasUsage;
    public TokenCount Usage;
    /// <summary>The block of a "host-row" record.</summary>
    public ContentBlock Block;
    public Slice Iterations, ToolUseResult, Quota, Worktree;
}

/// <summary>Reads one line in one pass. Not thread safe: keeps the last folder, branch and model, which repeat on nearly all lines.</summary>
sealed class TranscriptParser
{
    byte[] _cwdRaw = [], _branchRaw = [], _modelRaw = [];
    string? _cwd, _branch, _model;

    /// <summary>message.content of the last line. A plain string gives one text block.</summary>
    public List<ContentBlock> Blocks { get; } = [];

    /// <summary>Records that are long or frequent and have no use here. They start with "type", so the first bytes decide.</summary>
    static bool IsIgnored(ReadOnlySpan<byte> l)
    {
        if (!l.StartsWith("{\"type\":\""u8)) return false;
        l = l[9..];
        return l.StartsWith("api-request"u8) || l.StartsWith("data-flow"u8) || l.StartsWith("atis-latch"u8) || l.StartsWith("bridge-session"u8) || l.StartsWith("file-history"u8)
            || l.StartsWith("call-started"u8) || l.StartsWith("tools-used"u8) || l.StartsWith("last-prompt"u8) || l.StartsWith("queue-operation"u8) || l.StartsWith("cost-state"u8) || l.StartsWith("attachment"u8);
    }

    /// <summary>False when the line is damaged. An unknown record gives true and <see cref="LineType.Other"/>.</summary>
    public bool TryParse(ReadOnlySpan<byte> line, string sessionId, out TranscriptLine r)
    {
        r = default;
        Blocks.Clear();
        if (IsIgnored(line)) return true;
        try
        {
            var j = new Utf8JsonReader(line);
            if (!j.Read() || j.TokenType != JsonTokenType.StartObject) return false;
            while (j.Read() && j.TokenType == JsonTokenType.PropertyName)
            {
                var n = j.ValueSpan;
                if (n.SequenceEqual("type"u8))
                {
                    j.Read();
                    if (j.TokenType != JsonTokenType.String) { j.Skip(); continue; }
                    if (j.ValueTextEquals("attachment"u8) || j.ValueTextEquals("system"u8)) return true;
                    r.Type = j.ValueTextEquals("user"u8) ? LineType.User : j.ValueTextEquals("assistant"u8) ? LineType.Assistant : j.ValueTextEquals("host-row"u8) ? LineType.HostRow
                        : j.ValueTextEquals("custom-title"u8) ? LineType.CustomTitle : j.ValueTextEquals("ai-title"u8) ? LineType.AiTitle : j.ValueTextEquals("agent-name"u8) ? LineType.AgentName
                        : j.ValueTextEquals("relocated"u8) ? LineType.Relocated : j.ValueTextEquals("worktree-state"u8) ? LineType.WorktreeState : j.ValueTextEquals("pr-link"u8) ? LineType.PrLink : LineType.Other;
                }
                else if (n.SequenceEqual("message"u8)) Message(ref j, ref r);
                else if (n.SequenceEqual("toolUseResult"u8)) r.ToolUseResult = Json.Skip(ref j);
                else if (n.SequenceEqual("uuid"u8)) r.Uuid = Json.String(ref j);
                else if (n.SequenceEqual("sessionId"u8)) { j.Read(); r.IsOwn = j.TokenType == JsonTokenType.String && j.ValueTextEquals(sessionId); j.Skip(); }
                else if (n.SequenceEqual("timestamp"u8)) { j.Read(); if (j.TokenType == JsonTokenType.String && j.TryGetDateTimeOffset(out var t)) r.At = t.ToUnixTimeMilliseconds(); else j.Skip(); }
                else if (n.SequenceEqual("cwd"u8)) r.Cwd = Json.Cached(ref j, ref _cwdRaw, ref _cwd);
                else if (n.SequenceEqual("gitBranch"u8)) r.GitBranch = Json.Cached(ref j, ref _branchRaw, ref _branch);
                else if (n.SequenceEqual("isVirtual"u8)) r.IsVirtual = Json.Bool(ref j);
                else if (n.SequenceEqual("isMeta"u8)) r.IsMeta = Json.Bool(ref j);
                else if (n.SequenceEqual("isCompactSummary"u8)) r.IsCompactSummary = Json.Bool(ref j);
                else if (n.SequenceEqual("isApiErrorMessage"u8)) r.IsApiError = Json.Bool(ref j);
                else if (n.SequenceEqual("ranByToolUseId"u8)) r.RanBy = Json.String(ref j);
                else if (n.SequenceEqual("origin"u8)) r.Origin = Kind(ref j);
                else if (n.SequenceEqual("quotaLimits"u8)) r.Quota = Json.Skip(ref j);
                else if (n.SequenceEqual("block"u8)) { j.Read(); if (j.TokenType == JsonTokenType.StartObject) r.Block = Block(ref j); else j.Skip(); }
                else if (n.SequenceEqual("worktreeSession"u8)) r.Worktree = Json.Skip(ref j);
                else if (n.SequenceEqual("customTitle"u8) || n.SequenceEqual("aiTitle"u8) || n.SequenceEqual("agentName"u8) || n.SequenceEqual("relocatedCwd"u8)) r.Value = Json.String(ref j);
                else if (n.SequenceEqual("prNumber"u8)) r.Number = (int)Json.Long(ref j);
                else if (n.SequenceEqual("prUrl"u8)) r.Url = Json.String(ref j);
                else if (n.SequenceEqual("prRepository"u8)) r.Repository = Json.String(ref j);
                else { j.Read(); j.Skip(); }
            }
            return true;
        }
        catch (Exception e) when (Json.IsDamage(e)) { r = default; return false; }
    }

    static string? Kind(ref Utf8JsonReader j)
    {
        j.Read();
        if (j.TokenType != JsonTokenType.StartObject) { bool set = j.TokenType != JsonTokenType.Null; j.Skip(); return set ? "?" : null; }
        string? kind = "?";
        while (j.Read() && j.TokenType == JsonTokenType.PropertyName) { if (j.ValueTextEquals("kind"u8)) kind = Json.String(ref j) ?? "?"; else { j.Read(); j.Skip(); } }
        return kind;
    }

    void Message(ref Utf8JsonReader j, ref TranscriptLine r)
    {
        j.Read();
        if (j.TokenType != JsonTokenType.StartObject) { j.Skip(); return; }
        while (j.Read() && j.TokenType == JsonTokenType.PropertyName)
        {
            if (j.ValueTextEquals("content"u8))
            {
                j.Read();
                if (j.TokenType == JsonTokenType.StartArray) { while (j.Read() && j.TokenType != JsonTokenType.EndArray) if (j.TokenType == JsonTokenType.StartObject) Blocks.Add(Block(ref j)); else j.Skip(); }
                else if (j.TokenType == JsonTokenType.String) Blocks.Add(new() { Type = BlockType.Text, Text = new((int)j.TokenStartIndex, (int)j.BytesConsumed) });
                else j.Skip();
            }
            else if (j.ValueTextEquals("id"u8)) r.MessageId = Json.String(ref j);
            else if (j.ValueTextEquals("model"u8)) r.Model = Json.Cached(ref j, ref _modelRaw, ref _model);
            else if (j.ValueTextEquals("usage"u8))
            {
                j.Read();
                if (j.TokenType != JsonTokenType.StartObject) { j.Skip(); continue; }
                r.HasUsage = true;
                while (j.Read() && j.TokenType == JsonTokenType.PropertyName)
                    if (j.ValueTextEquals("iterations"u8)) r.Iterations = Json.Skip(ref j);
                    else if (!Tokens(ref j, ref r.Usage)) { j.Read(); j.Skip(); }
            }
            else { j.Read(); j.Skip(); }
        }
    }

    /// <summary>The reader stands on the start of the object.</summary>
    static ContentBlock Block(ref Utf8JsonReader j)
    {
        var b = default(ContentBlock);
        while (j.Read() && j.TokenType == JsonTokenType.PropertyName)
        {
            if (j.ValueTextEquals("type"u8))
            {
                j.Read();
                if (j.TokenType != JsonTokenType.String) { j.Skip(); continue; }
                b.Type = j.ValueTextEquals("text"u8) ? BlockType.Text : j.ValueTextEquals("tool_result"u8) ? BlockType.ToolResult : j.ValueTextEquals("image"u8) ? BlockType.Image
                    : j.ValueTextEquals("tool_use"u8) || j.ValueTextEquals("server_tool_use"u8) ? BlockType.ToolUse : BlockType.Other;
            }
            else if (j.ValueTextEquals("id"u8) || j.ValueTextEquals("tool_use_id"u8)) b.Id = Json.String(ref j);
            else if (j.ValueTextEquals("name"u8)) b.Name = Json.String(ref j);
            else if (j.ValueTextEquals("text"u8)) b.Text = Json.Skip(ref j);
            else if (j.ValueTextEquals("input"u8)) b.Input = Json.Skip(ref j);
            else if (j.ValueTextEquals("content"u8)) b.Content = Json.Skip(ref j);
            else if (j.ValueTextEquals("is_error"u8)) b.IsError = Json.Bool(ref j);
            else { j.Read(); j.Skip(); }
        }
        return b;
    }

    /// <summary>Reads the property when it is one of the four token fields.</summary>
    static bool Tokens(ref Utf8JsonReader j, ref TokenCount t)
    {
        if (j.ValueTextEquals("input_tokens"u8)) t.Input = Json.Long(ref j);
        else if (j.ValueTextEquals("cache_creation_input_tokens"u8)) t.CacheWrite = Json.Long(ref j);
        else if (j.ValueTextEquals("cache_read_input_tokens"u8)) t.CacheRead = Json.Long(ref j);
        else if (j.ValueTextEquals("output_tokens"u8)) t.Output = Json.Long(ref j);
        else return false;
        return true;
    }

    /// <summary>Calls to the advisor model. Their tokens are not in the main numbers of the message.</summary>
    public static void AdvisorCalls(ReadOnlySpan<byte> line, Slice iterations, List<(int Index, string? Model, TokenCount Usage)> into)
    {
        into.Clear();
        if (iterations.IsEmpty || iterations.Of(line).IndexOf("advisor_message"u8) < 0) return;
        var j = new Utf8JsonReader(iterations.Of(line));
        if (!j.Read() || j.TokenType != JsonTokenType.StartArray) return;
        for (int i = 0; j.Read() && j.TokenType != JsonTokenType.EndArray; i++)
        {
            if (j.TokenType != JsonTokenType.StartObject) { j.Skip(); continue; }
            string? type = null, model = null; var t = default(TokenCount);
            while (j.Read() && j.TokenType == JsonTokenType.PropertyName)
                if (j.ValueTextEquals("type"u8)) type = Json.String(ref j);
                else if (j.ValueTextEquals("model"u8)) model = Json.String(ref j);
                else if (!Tokens(ref j, ref t)) { j.Read(); j.Skip(); }
            if (type == "advisor_message") into.Add((i, model, t));
        }
    }
}

/// <summary>Small helpers for forward-only reading. Each one starts on the property name and ends on the last token of the value.</summary>
static class Json
{
    /// <summary>A damaged line, or a field that changed its type.</summary>
    public static bool IsDamage(Exception e) => e is JsonException or InvalidOperationException or FormatException or OverflowException;

    public static Slice Skip(ref Utf8JsonReader j, int origin = 0)
    {
        j.Read();
        int start = (int)j.TokenStartIndex;
        j.Skip();
        return new(origin + start, origin + (int)j.BytesConsumed);
    }

    public static string? String(ref Utf8JsonReader j)
    {
        j.Read();
        if (j.TokenType == JsonTokenType.String) return j.GetString();
        j.Skip();
        return null;
    }

    public static bool Bool(ref Utf8JsonReader j) { j.Read(); bool b = j.TokenType == JsonTokenType.True; j.Skip(); return b; }

    public static long Long(ref Utf8JsonReader j)
    {
        j.Read();
        if (j.TokenType == JsonTokenType.Number) return j.TryGetInt64(out var v) ? v : j.TryGetDouble(out var d) && Math.Abs(d) < 9e18 ? (long)d : 0;
        j.Skip();
        return 0;
    }

    public static string? Cached(ref Utf8JsonReader j, ref byte[] raw, ref string? value)
    {
        j.Read();
        if (j.TokenType != JsonTokenType.String) { j.Skip(); return null; }
        if (value is not null && j.ValueSpan.SequenceEqual(raw)) return value;
        value = j.GetString(); raw = j.ValueSpan.ToArray();
        return value;
    }

    /// <summary>Decodes a JSON string value.</summary>
    public static string? Text(ReadOnlySpan<byte> line, Slice s)
    {
        if (s.IsEmpty) return null;
        var j = new Utf8JsonReader(s.Of(line));
        return j.Read() && j.TokenType == JsonTokenType.String ? j.GetString() : null;
    }

    /// <summary>A string, or the text blocks of an array.</summary>
    public static string? TextOrBlocks(ReadOnlySpan<byte> line, Slice s)
    {
        if (s.IsEmpty) return null;
        var j = new Utf8JsonReader(s.Of(line));
        if (!j.Read()) return null;
        if (j.TokenType == JsonTokenType.String) return j.GetString();
        if (j.TokenType != JsonTokenType.StartArray) return null;
        var sb = new StringBuilder();
        while (j.Read() && j.TokenType != JsonTokenType.EndArray)
        {
            if (j.TokenType != JsonTokenType.StartObject) { j.Skip(); continue; }
            while (j.Read() && j.TokenType == JsonTokenType.PropertyName)
                if (j.ValueTextEquals("text"u8)) sb.Append(String(ref j)).Append('\n'); else { j.Read(); j.Skip(); }
        }
        return sb.ToString();
    }
}
