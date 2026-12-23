using System.Text.Json;
using AgentRepos.Core.Model;

namespace AgentRepos.Core.Agents.Cursor;

internal sealed record TrackedRepo(string Path, IReadOnlyList<(string Branch, DateTimeOffset? At)> Branches);

/// <summary>One row of "composerHeaders": a chat without its messages.</summary>
internal sealed record ChatHeader(string Id, long CreatedAt, long? UpdatedAt, long Recency, bool Archived, bool Subagent, ulong Hash)
{
    public string? Title { get; private set; }
    public string? ParentId { get; private set; }
    /// <summary>Folder of a window with a single folder.</summary>
    public string? Folder { get; private set; }
    /// <summary>".code-workspace" file of a window with several folders.</summary>
    public string? WorkspaceFile { get; private set; }
    /// <summary>Repositories and branches that the chat interacted with. Not a proof that it created them.</summary>
    public IReadOnlyList<TrackedRepo> Repos { get; private set; } = [];
    public string? CreatedOnBranch { get; private set; }
    public string? CommittedToBranch { get; private set; }
    public IReadOnlyList<(string Branch, DateTimeOffset? At)> Branches { get; private set; } = [];

    public static ChatHeader Parse(string id, long created, long? updated, long recency, bool archived, bool subagent, ReadOnlySpan<byte> json)
    {
        ulong hash = CursorJson.Hash(json) ^ (ulong)recency * 31 ^ (archived ? 1UL : 0) ^ (subagent ? 2UL : 0);
        var h = new ChatHeader(id, created, updated, recency, archived, subagent, hash);
        try
        {
            var r = new Utf8JsonReader(json);
            using var d = JsonDocument.ParseValue(ref r);
            h.Read(d.RootElement);
        }
        catch (Exception e) when (CursorJson.IsDamage(e)) { }
        return h;
    }

    void Read(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object) return;
        Title = Str(e, "name");
        CreatedOnBranch = Str(e, "createdOnBranch");
        CommittedToBranch = Str(e, "committedToBranch");
        if (Obj(e, "subagentInfo") is { } s) ParentId = Str(s, "parentComposerId");
        if (Obj(e, "workspaceIdentifier") is { } w) { Folder = PathOf(w, "uri"); WorkspaceFile = PathOf(w, "configPath"); }
        if (e.TryGetProperty("trackedGitRepos", out var t) && t.ValueKind == JsonValueKind.Array)
            Repos = [.. t.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object).Select(x => (Path: Str(x, "repoPath"), x)).Where(x => x.Path is not null).Select(x => new TrackedRepo(x.Path!, BranchList(x.x)))];
        Branches = BranchList(e);
        if (Obj(e, "activeBranch") is { } a && Branch(a) is { } b && !Branches.Any(x => x.Branch == b.Branch)) Branches = [.. Branches, b];
    }

    static List<(string, DateTimeOffset?)> BranchList(JsonElement e) =>
        e.TryGetProperty("branches", out var l) && l.ValueKind == JsonValueKind.Array ? [.. l.EnumerateArray().Select(Branch).OfType<(string, DateTimeOffset?)>()] : [];

    static (string Branch, DateTimeOffset? At)? Branch(JsonElement e) =>
        e.ValueKind == JsonValueKind.Object && Str(e, "branchName") is { } b
            ? (b, e.TryGetProperty("lastInteractionAt", out var t) && t.ValueKind == JsonValueKind.Number && t.TryGetInt64(out var ms) ? CursorJson.Time(ms) : null) : null;

    /// <summary>"fsPath" can be missing. Then "path" has the form "/d:/folder".</summary>
    static string? PathOf(JsonElement e, string name) =>
        Obj(e, name) is { } u && PathNorm.Native(Str(u, "fsPath") ?? Str(u, "path")) is { Length: > 0 } p ? p : null;

    static JsonElement? Obj(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object ? v : null;
    static string? Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;

    public DateTimeOffset? Started => CursorJson.Time(CreatedAt);
    public DateTimeOffset? LastActive => CursorJson.Time(UpdatedAt ?? CreatedAt);

    /// <summary>The recorded repository, when there is only one. Else a branch name cannot be connected to a folder.</summary>
    string? OnlyRepo => Repos.Count == 1 ? Repos[0].Path : null;

    /// <summary>The branch to show: the one at the start, else the only one that the chat interacted with.</summary>
    public string? DisplayBranch
    {
        get
        {
            if (CreatedOnBranch is not null) return CreatedOnBranch;
            var all = Repos.SelectMany(r => r.Branches).Concat(Branches).Select(b => b.Branch).Distinct().Take(2).ToList();
            return all.Count == 1 ? all[0] : null;
        }
    }

    public IEnumerable<BranchLink> Links()
    {
        foreach (var r in Repos) foreach (var (b, at) in r.Branches) yield return new(Id, b, r.Path, BranchRelation.Interacted, at);
        // These fields have no repository. A name such as "main" without one would fit every repository.
        if (OnlyRepo is not { } only) yield break;
        foreach (var (b, at) in Branches) if (!Repos[0].Branches.Any(x => x.Branch == b)) yield return new(Id, b, only, BranchRelation.Interacted, at);
        if (CommittedToBranch is { } c) yield return new(Id, c, only, BranchRelation.Wrote, LastActive);
    }
}
