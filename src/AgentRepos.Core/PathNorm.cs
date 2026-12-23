namespace AgentRepos.Core;

/// <summary>
/// One spelling for paths. Agents write the same folder as D:\x, D:/x, /d/x, \\?\D:\x, file:///D:/x and file:///d%3A/x.
/// </summary>
public static class PathNorm
{
    /// <summary>Comparison key: lower case, '/', no trailing slash, for example "d:/src/app". Empty when the path is not absolute.</summary>
    public static string Key(string? path) => Absolute(path).ToLowerInvariant();

    /// <summary>Windows spelling with the original case, for example "D:\src\App". Empty when the path is not absolute.</summary>
    public static string Native(string? path)
    {
        var p = Absolute(path);
        if (p.Length == 0) return "";
        p = p.Replace('/', '\\');
        if (p.Length >= 2 && p[1] == ':') p = char.ToUpperInvariant(p[0]) + p[1..];
        return p.Length == 2 ? p + "\\" : p;
    }

    /// <summary>True when <paramref name="key"/> is the folder or is in it. Both are keys.</summary>
    public static bool IsUnder(string key, string folderKey) =>
        folderKey.Length > 0 && key.StartsWith(folderKey, StringComparison.Ordinal) && (key.Length == folderKey.Length || key[folderKey.Length] == '/');

    static string Absolute(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        var p = path.Trim().Trim('"');
        if (p.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            p = Uri.UnescapeDataString(p[5..]).Replace('\\', '/').TrimStart('/');
            // file://server/share is not used by any agent. A drive letter must follow.
            if (p.Length < 2 || p[1] != ':') return "";
        }
        p = p.Replace('\\', '/');
        if (p.StartsWith("//?/UNC/", StringComparison.OrdinalIgnoreCase)) p = "//" + p[8..];
        else if (p.StartsWith("//?/", StringComparison.Ordinal) || p.StartsWith("//./", StringComparison.Ordinal)) p = p[4..];
        if (p.StartsWith("/cygdrive/", StringComparison.OrdinalIgnoreCase)) p = p[9..];
        else if (p.StartsWith("/mnt/", StringComparison.OrdinalIgnoreCase) && p.Length >= 6 && char.IsAsciiLetter(p[5]) && (p.Length == 6 || p[6] == '/')) p = p[4..];
        // /d:/x  ->  d:/x
        if (p.Length >= 3 && p[0] == '/' && char.IsAsciiLetter(p[1]) && p[2] == ':') p = p[1..];
        // /d/x  ->  d:/x
        else if (p.Length >= 2 && p[0] == '/' && char.IsAsciiLetter(p[1]) && (p.Length == 2 || p[2] == '/')) p = p[1] + ":" + p[2..];
        bool unc = p.StartsWith("//", StringComparison.Ordinal);
        bool drive = p.Length >= 2 && char.IsAsciiLetter(p[0]) && p[1] == ':' && (p.Length == 2 || p[2] == '/');
        if (!unc && !drive) return "";
        if (p.Contains("/./") || p.Contains("/../") || p.EndsWith("/.") || p.EndsWith("/..") || p.IndexOf("//", 1, StringComparison.Ordinal) >= 0) p = Collapse(p, unc);
        return p.TrimEnd('/');
    }

    static string Collapse(string p, bool unc)
    {
        var parts = new List<string>();
        foreach (var s in p.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (s == ".") continue;
            if (s == "..") { if (parts.Count > 1) parts.RemoveAt(parts.Count - 1); continue; }
            parts.Add(s);
        }
        return (unc ? "//" : "") + string.Join('/', parts);
    }
}
