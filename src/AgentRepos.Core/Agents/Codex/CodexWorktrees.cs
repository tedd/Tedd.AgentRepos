using System.Text.Json;
using AgentRepos.Core.Model;

namespace AgentRepos.Core.Agents.Codex;

/// <summary>
/// Codex writes "codex-thread.json" with the owner thread in the admin folder of a worktree. This is direct proof, and it exists
/// also when the database has no entry.
/// </summary>
internal static class CodexWorktrees
{
    public static List<AgentWorktree> AddOwners(CodexHome home, List<AgentWorktree> known)
    {
        var byKey = known.ToDictionary(w => PathNorm.Key(w.Path));
        foreach (var folder in known.Select(w => PathNorm.Native(w.Path)).Concat(home.WorktreeRoots().SelectMany(Folders)).DistinctBy(PathNorm.Key).ToList())
            if (Owner(folder) is { } o)
            {
                var key = PathNorm.Key(folder);
                byKey[key] = byKey.TryGetValue(key, out var w) ? w with { SourceId = o.Thread, RepoPath = o.Repo ?? w.RepoPath } : new(folder, null, null, o.Repo, o.CreatedAt, o.Thread, CodexTables.Registry);
            }
        return [.. byKey.Values];
    }

    /// <summary>(root)/(name) or (root)/(name)/(repository folder).</summary>
    static IEnumerable<string> Folders(string root)
    {
        if (!Directory.Exists(root)) return [];
        var o = new EnumerationOptions { IgnoreInaccessible = true };
        return Directory.EnumerateDirectories(root, "*", o).SelectMany(d => File.Exists(Path.Combine(d, ".git")) ? [d] : Directory.EnumerateDirectories(d, "*", o)).ToList();
    }

    static (string Thread, string? Repo, DateTimeOffset? CreatedAt)? Owner(string folder)
    {
        try
        {
            var link = Path.Combine(folder, ".git");
            if (Text(link) is not { } git || !git.StartsWith("gitdir:", StringComparison.Ordinal)) return null;
            var admin = PathNorm.Native(git[7..].Trim());
            if (admin.Length == 0 || Text(Path.Combine(admin, "codex-thread.json")) is not { } json) return null;
            // A copied folder has the link of the original. The admin folder names the real one.
            if (Text(Path.Combine(admin, "gitdir")) is { } back && PathNorm.Key(back.Trim()) != PathNorm.Key(link)) return null;
            using var d = JsonDocument.Parse(json);
            if (d.RootElement.Text("ownerThreadId") is not { Length: > 0 } thread) return null;
            int at = admin.LastIndexOf("\\.git\\worktrees\\", StringComparison.OrdinalIgnoreCase);
            return (thread, at > 0 ? admin[..at] : null, new DateTimeOffset(Directory.GetCreationTimeUtc(admin)));
        }
        catch (JsonException) { return null; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    static string? Text(string path)
    {
        if (!File.Exists(path)) return null;
        using var r = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        var buf = new char[4096];
        return new string(buf, 0, r.ReadBlock(buf));
    }
}
