using AgentRepos.Core.Model;

namespace AgentRepos.Core.Agents.Antigravity;

/// <summary>Worktrees that Antigravity made in its own folder, as "worktrees/repository/name". Reads only the small files that git keeps for a worktree.</summary>
static class OwnWorktrees
{
    public static List<AgentWorktree> Find(IEnumerable<AntigravityStore> stores)
    {
        var l = new List<AgentWorktree>();
        foreach (var s in stores)
            try
            {
                if (!Directory.Exists(s.Worktrees)) continue;
                foreach (var a in Directory.EnumerateDirectories(s.Worktrees))
                {
                    if (Read(a) is { } w) { l.Add(w); continue; }
                    foreach (var b in Directory.EnumerateDirectories(a)) if (Read(b) is { } v) l.Add(v);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return l;
    }

    static AgentWorktree? Read(string folder)
    {
        // In a worktree, ".git" is a file: "gitdir: D:/src/app/.git/worktrees/name".
        if (FirstLine(Path.Combine(folder, ".git")) is not { } line || !line.StartsWith("gitdir: ", StringComparison.Ordinal)) return null;
        var admin = line[8..].Trim().Replace('\\', '/');
        int i = admin.LastIndexOf("/.git/worktrees/", StringComparison.OrdinalIgnoreCase);
        var head = FirstLine(Path.Combine(admin, "HEAD"));
        const string mark = "ref: refs/heads/";
        return new(folder, head?.StartsWith(mark, StringComparison.Ordinal) == true ? head[mark.Length..].Trim() : null, null, i > 0 ? admin[..i] : null,
            new DateTimeOffset(Directory.GetCreationTimeUtc(folder)), null, "the worktree folder of Antigravity");
    }

    static string? FirstLine(string path)
    {
        if (!File.Exists(path)) return null;
        using var r = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        return r.ReadLine();
    }
}
