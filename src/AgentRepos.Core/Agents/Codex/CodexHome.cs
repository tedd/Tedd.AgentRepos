using System.Globalization;

namespace AgentRepos.Core.Agents.Codex;

/// <summary>Finds the files of Codex. The databases have a version number in the file name; the highest number is in use.</summary>
internal sealed class CodexHome
{
    public string Root { get; }
    public string Sessions => Path.Combine(Root, "sessions");
    public string ArchivedSessions => Path.Combine(Root, "archived_sessions");
    public string? StateDb => Newest("state_");
    public string? HistoryDb => Newest("thread_history_");

    public CodexHome(AgentPaths paths)
    {
        // CODEX_HOME belongs to the current user. Another profile folder (a test) must not follow it.
        var moved = PathNorm.Key(paths.UserProfile) == PathNorm.Key(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))
            ? PathNorm.Native(Environment.GetEnvironmentVariable("CODEX_HOME")) : "";
        Root = moved.Length > 0 ? moved : Path.Combine(paths.UserProfile, ".codex");
    }

    string? Newest(string prefix)
    {
        if (!Directory.Exists(Root)) return null;
        (int Version, string? Path) best = (-1, null);
        foreach (var f in Directory.EnumerateFiles(Root, prefix + "*.sqlite"))
            if (int.TryParse(Path.GetFileNameWithoutExtension(f.AsSpan())[prefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out int v) && v > best.Version) best = (v, f);
        return best.Path;
    }

    /// <summary>Folders in which Codex makes worktrees: the default one and the one from the settings.</summary>
    public IEnumerable<string> WorktreeRoots()
    {
        yield return Path.Combine(Root, "worktrees");
        if (ConfiguredWorktreeRoot() is { } own) yield return own;
    }

    /// <summary>Reads only this one key. Other parts of config.toml can hold secrets.</summary>
    string? ConfiguredWorktreeRoot()
    {
        try
        {
            using var r = new StreamReader(new FileStream(Path.Combine(Root, "config.toml"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            bool desktop = false;
            while (r.ReadLine() is { } line)
            {
                var l = line.AsSpan().Trim();
                if (l.StartsWith("[")) { desktop = l.StartsWith("[desktop]"); continue; }
                if (!desktop || !l.StartsWith("git-worktree-root")) continue;
                int eq = l.IndexOf('=');
                if (eq < 0) return null;
                var v = l[(eq + 1)..].Trim();
                if (v.Length < 2 || v[0] is not ('"' or '\'')) return null;
                int end = v[1..].IndexOf(v[0]);
                if (end < 0) return null;
                var text = v.Slice(1, end).ToString();
                return PathNorm.Native(v[0] == '"' ? text.Replace("\\\\", "\\") : text) is { Length: > 0 } p ? p : null;
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return null;
    }
}
