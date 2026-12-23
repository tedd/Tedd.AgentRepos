using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentRepos.Core.Agents.Claude;

/// <param name="Start">Unix ms.</param>
/// <param name="End">Unix ms, 0 when not known yet.</param>
sealed record CallTime(string Id, long Start, long End);

/// <summary>Everything the transcript reader must know to go on in the middle of a file. Stored in the cursor.</summary>
sealed class TranscriptState
{
    public string? Title { get; set; }
    /// <summary>0 first prompt, 1 session name, 2 generated title, 3 custom title.</summary>
    public int TitleRank { get; set; }
    public string? Folder { get; set; }
    public string? StartBranch { get; set; }
    public string? LastBranch { get; set; }
    public string? Model { get; set; }
    public long First { get; set; }
    public long Last { get; set; }
    public bool HasUsage { get; set; }
    public bool HasTask { get; set; }
    public string? Parent { get; set; }
    /// <summary>File positions of tool calls without a result. The call is read again from there, so no command is stored here.</summary>
    public List<long>? Pending { get; set; }
    /// <summary>The last script calls (REPL). Their inner calls come later in the file.</summary>
    public List<CallTime>? Scripts { get; set; }
    /// <summary>True times of inner calls whose own lines are not written yet.</summary>
    public List<CallTime>? Inner { get; set; }
}

sealed record DesktopPull(int Number, string Url, string? Repository, string? Branch, string? State);

/// <summary>The useful part of a session file of the desktop app. Stored in the cursor of the file.</summary>
sealed record DesktopSession
{
    public required string Id { get; init; }
    /// <summary>Name of the transcript.</summary>
    public string? Cli { get; init; }
    public List<string>? Prior { get; init; }
    public string? Title { get; init; }
    public string? Model { get; init; }
    public string? Cwd { get; init; }
    public string? Origin { get; init; }
    public string? Branch { get; init; }
    public string? SourceBranch { get; init; }
    public long Created { get; init; }
    public long Active { get; init; }
    public long Focused { get; init; }
    public bool Archived { get; init; }
    public long ArchivedAt { get; init; }
    public bool Unavailable { get; init; }
    public int Turns { get; init; }
    /// <summary>"branch", or "folder NUL branch".</summary>
    public List<string>? Written { get; init; }
    public List<string>? Worked { get; init; }
    public List<DesktopPull>? Pulls { get; init; }

    [JsonIgnore] public string SourceId => Cli ?? Id;
    [JsonIgnore] public bool HasWorktree => Branch is not null && Cwd is not null && Origin is not null && PathNorm.Key(Cwd) != PathNorm.Key(Origin);
    /// <summary>The app removes the worktree and its changes 30 days after the session was archived or last opened.</summary>
    [JsonIgnore] public DateTimeOffset? DeletionRisk =>
        Archived && Math.Max(ArchivedAt > 0 ? ArchivedAt : Active, Focused) is > 0 and var t ? DateTimeOffset.FromUnixTimeMilliseconds(t).AddDays(30) : null;
}

/// <summary>A worktree that the app listed at some time. The app forgets entries, this list does not.</summary>
sealed record RegisteredWorktree(string Path, long Created, string? Branch, string? SourceBranch, string? Repo, string? Session, bool Pooled, string? RemoteUrl);

/// <param name="Reset">Unix seconds.</param>
/// <param name="At">Unix ms, the time of the refused request.</param>
sealed record ModelLimit(long Reset, long At);

sealed record QuotaState
{
    /// <summary>Unix seconds, from the last refused request of the weekly limit for all models.</summary>
    public long WeeklyReset { get; init; }
    /// <summary>Unix ms.</summary>
    public long WeeklyAt { get; init; }
    public long FiveHourReset { get; init; }
    public long FiveHourAt { get; init; }
    /// <summary>The weekly limits of single models, for example "opus".</summary>
    public ImmutableDictionary<string, ModelLimit> Models { get; init; } = ImmutableDictionary<string, ModelLimit>.Empty;
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault)]
[JsonSerializable(typeof(TranscriptState))]
[JsonSerializable(typeof(DesktopSession))]
[JsonSerializable(typeof(List<RegisteredWorktree>))]
[JsonSerializable(typeof(QuotaState))]
sealed partial class ClaudeJson : JsonSerializerContext
{
    /// <summary>Null when the text is missing or damaged. Then the file is read again.</summary>
    public static T? Parse<T>(string? json, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type) where T : class
    {
        if (string.IsNullOrEmpty(json)) return null;
        try { return JsonSerializer.Deserialize(json, type); }
        catch (JsonException) { return null; }
    }
}
