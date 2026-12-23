using System.Text.Json;

namespace AgentRepos.Core.Agents.Cursor;

/// <summary>One message ("bubble") of a chat. The object is used again for the next one, so that its buffers stay.</summary>
internal sealed class CursorBubble
{
    public const int User = 1, Assistant = 2;
    /// <summary>"capabilityType": 0 = text, 15 = tool call, 30 = thinking.</summary>
    public const int ToolCall = 15, Thinking = 30;

    public int Type, Capability;
    public string? Text, Model, ToolName, ToolStatus, ToolCallId, Decision, Output;
    public DateTimeOffset? At, Ended;
    /// <summary>Written by Cursor in the name of the user, for example when a background task ends.</summary>
    public bool Simulated;
    public long Input, OutputTokens;
    public ToolArgs Args;
    public ToolKind Kind;
    public string Tool = "Tool";
    /// <summary>Exit code of a shell call. Null when it is not known.</summary>
    public int? ExitCode;
    public bool Rejected;

    byte[] _text = [], _inner = [];

    public bool IsTool => ToolName is not null;
    /// <summary>The call still runs. Its arguments and result can change.</summary>
    public bool IsOpen => IsTool && ToolStatus is not (null or "completed" or "error" or "cancelled");

    public bool Read(ReadOnlySpan<byte> json)
    {
        Type = Capability = 0;
        Text = Model = ToolName = ToolStatus = ToolCallId = Decision = Output = null;
        At = Ended = null; Simulated = Rejected = false; Input = OutputTokens = 0; Args = default; ExitCode = null; Kind = ToolKind.Other; Tool = "Tool";
        try
        {
            var r = new Utf8JsonReader(json);
            if (!r.Read() || r.TokenType != JsonTokenType.StartObject) return false;
            while (CursorJson.NextProperty(ref r))
            {
                if (r.ValueTextEquals("type"u8)) { r.Read(); Type = (int)CursorJson.Long(ref r); }
                else if (r.ValueTextEquals("text"u8)) { r.Read(); Text = CursorJson.Text(ref r); }
                else if (r.ValueTextEquals("createdAt"u8)) { r.Read(); At = CursorJson.Time(ref r); }
                else if (r.ValueTextEquals("completedAtMs"u8)) { r.Read(); Ended = CursorJson.Time(ref r); }
                else if (r.ValueTextEquals("capabilityType"u8)) { r.Read(); Capability = (int)CursorJson.Long(ref r); }
                else if (r.ValueTextEquals("isSimulatedMsg"u8)) { r.Read(); Simulated = r.TokenType == JsonTokenType.True; }
                else if (r.ValueTextEquals("modelInfo"u8)) { r.Read(); ReadModel(ref r); }
                else if (r.ValueTextEquals("tokenCount"u8)) { r.Read(); ReadTokens(ref r); }
                else if (r.ValueTextEquals("toolFormerData"u8)) { r.Read(); ReadTool(ref r, json); }
                else { r.Skip(); continue; }
                r.Skip();
            }
            return Type is User or Assistant;
        }
        catch (Exception e) when (CursorJson.IsDamage(e)) { return false; }
    }

    void ReadModel(ref Utf8JsonReader r)
    {
        if (r.TokenType != JsonTokenType.StartObject) return;
        while (CursorJson.NextProperty(ref r))
        {
            bool name = r.ValueTextEquals("modelName"u8);
            r.Read();
            if (name) Model = CursorJson.Text(ref r);
            r.Skip();
        }
    }

    void ReadTokens(ref Utf8JsonReader r)
    {
        if (r.TokenType != JsonTokenType.StartObject) return;
        while (CursorJson.NextProperty(ref r))
        {
            bool input = r.ValueTextEquals("inputTokens"u8), output = r.ValueTextEquals("outputTokens"u8);
            r.Read();
            if (input) Input = Math.Max(0, CursorJson.Long(ref r));
            if (output) OutputTokens = Math.Max(0, CursorJson.Long(ref r));
            r.Skip();
        }
    }

    void ReadTool(ref Utf8JsonReader r, ReadOnlySpan<byte> json)
    {
        if (r.TokenType != JsonTokenType.StartObject) return;
        // The arguments and the result are JSON texts in JSON strings. Their places are kept until the tool is known.
        Range parameters = default, rawArguments = default, result = default;
        while (CursorJson.NextProperty(ref r))
        {
            if (r.ValueTextEquals("name"u8)) { r.Read(); ToolName = CursorJson.Text(ref r); }
            else if (r.ValueTextEquals("status"u8)) { r.Read(); ToolStatus = CursorJson.Text(ref r); }
            else if (r.ValueTextEquals("toolCallId"u8)) { r.Read(); ToolCallId = CursorJson.Text(ref r); }
            else if (r.ValueTextEquals("userDecision"u8)) { r.Read(); Decision = CursorJson.Text(ref r); }
            else if (r.ValueTextEquals("params"u8)) { r.Read(); parameters = Place(ref r); }
            else if (r.ValueTextEquals("rawArgs"u8)) { r.Read(); rawArguments = Place(ref r); }
            else if (r.ValueTextEquals("result"u8)) { r.Read(); result = Place(ref r); }
            else r.Read();
            r.Skip();
        }
        if (ToolName is null) return;
        (Tool, Kind) = CursorTool.Describe(ToolName);
        Args.WantPatch = Kind == ToolKind.Edit;
        if (!parameters.Equals(default)) Args.Read(CursorJson.Unescape(json[parameters], ref _text));
        if (!rawArguments.Equals(default) && NeedsRaw) Args.Read(CursorJson.Unescape(json[rawArguments], ref _text));
        if (Kind == ToolKind.Shell && !result.Equals(default)) ReadShellResult(CursorJson.Unescape(json[result], ref _text));
    }

    /// <summary>"rawArgs" repeats "params". It can hold whole files, so it is read only for something that is missing.</summary>
    bool NeedsRaw => Kind switch
    {
        ToolKind.Shell => Args.Command is null,
        ToolKind.Edit => ToolName == "apply_patch" || Args.Path is null || PathNorm.Key(Args.Path).Length == 0,
        ToolKind.Read => Args.Path is null,
        _ => Args.Main is null
    };

    static Range Place(ref Utf8JsonReader r) => r.TokenType == JsonTokenType.String ? (int)r.TokenStartIndex..(int)r.BytesConsumed : default;

    void ReadShellResult(ReadOnlySpan<byte> json)
    {
        bool background = false, interrupted = false, any = false;
        try
        {
            var r = new Utf8JsonReader(json);
            if (!r.Read() || r.TokenType != JsonTokenType.StartObject) return;
            while (CursorJson.NextProperty(ref r))
            {
                any = true;
                if (r.ValueTextEquals("output"u8)) { r.Read(); Output = CursorJson.Text(ref r); }
                else if (r.ValueTextEquals("exitCode"u8) || r.ValueTextEquals("exitCodeV2"u8)) { r.Read(); if (r.TokenType == JsonTokenType.Number) ExitCode = (int)CursorJson.Long(ref r); }
                else if (r.ValueTextEquals("rejected"u8)) { r.Read(); Rejected = r.TokenType == JsonTokenType.True; }
                else if (r.ValueTextEquals("notInterrupted"u8)) { r.Read(); interrupted = r.TokenType == JsonTokenType.False; }
                else if (r.ValueTextEquals("backgroundShellId"u8) || r.ValueTextEquals("isRunningInBackground"u8)) { r.Read(); background |= r.TokenType is JsonTokenType.Number or JsonTokenType.True; }
                else r.Read();
                r.Skip();
            }
        }
        catch (Exception e) when (CursorJson.IsDamage(e)) { return; }
        // Cursor leaves out the exit code when it is 0. A command in the background has none at all.
        if (any && ExitCode is null && !background && !interrupted && ToolStatus == "completed") ExitCode = 0;
    }

    /// <summary>True or false when Cursor recorded how the call ended, else null.</summary>
    public bool? Succeeded => Rejected || Decision == "rejected" || ToolStatus is "error" or "cancelled" ? false
        : Kind == ToolKind.Shell ? ExitCode is { } c ? c == 0 : null
        : ToolStatus == "completed" ? true : null;
}
