using System.Text.Json;
using AgentRepos.Core.Model;

namespace AgentRepos.Core.Agents.Cursor;

/// <summary>Lists that Cursor keeps outside of the chats: its worktrees, and the pull request of a branch.</summary>
internal static class CursorRegistry
{
    public const string WorktreeKey = "worktree.metadata", PullRequestPrefix = "branchMetadata.prUrl.v1::";
    public const string RegistryName = "the worktree list of Cursor";
    /// <summary>Cursor keeps this many of its worktrees per computer and deletes older ones, also with uncommitted work.</summary>
    public const int KeptWorktrees = 25;

    public static List<AgentWorktree> Worktrees(string? json, Func<string, bool> exists)
    {
        var l = new List<(AgentWorktree Tree, DateTimeOffset? Used, bool Managed)>();
        foreach (var e in Array(json))
        {
            if (Str(e, "path") is not { } path || PathNorm.Native(path) is not { Length: > 0 } native) continue;
            var created = Time(e, "createdAt");
            // The checkout starts without a branch, so there is no branch name to record.
            l.Add((new(native, null, null, Str(e, "sourceRepoRootPath"), created, null, RegistryName), Time(e, "lastAccessedAt") ?? created, Str(e, "ownership") == "cursor-managed"));
        }
        int n = 0;
        return [.. l.OrderByDescending(x => x.Used).Select(x => x.Managed && x.Used is not null && exists(x.Tree.Path) && ++n > KeptWorktrees ? x.Tree with { DeletionRisk = x.Used } : x.Tree)];
    }

    /// <summary>
    /// The record connects a pull request to a branch, not to a chat. It goes to the chat that used the branch last, in a folder with the name of the repository.
    /// </summary>
    public static List<PullRequestLink> PullRequests(List<(string Key, string Value)> items, IReadOnlyList<ChatHeader> chats)
    {
        var result = new List<PullRequestLink>();
        foreach (var (key, value) in items)
        {
            // branchMetadata.prUrl.v1::github.com/owner/name::branch
            var parts = key.Split("::", 3);
            if (parts.Length < 3 || parts[2].Length == 0) continue;
            string repo = parts[1], branch = parts[2], name = repo[(repo.LastIndexOf('/') + 1)..];
            string? url; DateTimeOffset? at;
            try { using var d = JsonDocument.Parse(value); url = Str(d.RootElement, "prUrl"); at = Time(d.RootElement, "updatedAt"); }
            catch (Exception e) when (CursorJson.IsDamage(e)) { continue; }
            if (url is null || !int.TryParse(url[(url.TrimEnd('/').LastIndexOf('/') + 1)..].TrimEnd('/'), out int number)) continue;
            var chat = chats.SelectMany(c => c.Repos.Where(r => Path.GetFileName(PathNorm.Key(r.Path)).Equals(name, StringComparison.OrdinalIgnoreCase))
                    .SelectMany(r => r.Branches).Where(b => b.Branch == branch).Select(b => (c.Id, b.At)))
                .OrderByDescending(x => x.At).ThenBy(x => x.Id, StringComparer.Ordinal).FirstOrDefault();
            if (chat.Id is null) continue;
            int slash = repo.IndexOf('/');
            result.Add(new(chat.Id, url, number, slash > 0 ? repo[(slash + 1)..] : repo, branch, null, at));
        }
        return result;
    }

    static List<JsonElement> Array(string? json)
    {
        if (json is null) return [];
        try
        {
            using var d = JsonDocument.Parse(json);
            return d.RootElement.ValueKind == JsonValueKind.Array ? [.. d.RootElement.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object).Select(e => e.Clone())] : [];
        }
        catch (Exception e) when (CursorJson.IsDamage(e)) { return []; }
    }

    static string? Str(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;
    static DateTimeOffset? Time(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var ms) ? CursorJson.Time(ms) : null;
}
