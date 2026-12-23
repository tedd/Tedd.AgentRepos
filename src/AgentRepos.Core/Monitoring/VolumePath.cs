using static AgentRepos.Core.Monitoring.UsnNative;

namespace AgentRepos.Core.Monitoring;

/// <param name="Volume">Root folder with a trailing backslash, for example "D:\" or "\\server\share\".</param>
/// <param name="Relative">"\dir\sub" with junctions resolved, or empty for the root folder.</param>
internal readonly record struct VolumePath(string Volume, string Relative)
{
    public string Full => Relative.Length == 0 ? Volume : Volume[..^1] + Relative;

    /// <summary>Works for folders that do not exist (yet): then the deepest existing parent is resolved. Null when the path is not absolute.</summary>
    public static VolumePath? Of(string path)
    {
        var native = PathNorm.Native(path);
        if (native.Length == 0) return null;
        var root = Path.GetPathRoot(native) is { Length: > 0 } r ? r : native;
        if (IsNetwork(root)) return Split(native, null, "");
        var head = native; var tail = "";
        while (true)
        {
            using (var h = OpenForQuery(head))
                if (!h.IsInvalid)
                {
                    if (FinalPath(h, VOLUME_NAME_DOS) is not { } dos) break;
                    return Split(dos, FinalPath(h, VOLUME_NAME_NONE), tail);
                }
            if (head.Length <= root.Length) break;
            int cut = head.LastIndexOf('\\');
            tail = head[cut..] + tail;
            head = cut < root.Length ? root : head[..cut];
        }
        return Split(native, null, "");
    }

    /// <summary>These are never opened here, because a server that does not answer blocks the call for a long time.</summary>
    public static bool IsNetwork(string root) =>
        root.StartsWith(@"\\", StringComparison.Ordinal) || root is [var letter, ':', ..] && char.IsAsciiLetter(letter) && new DriveInfo(root[..1]).DriveType == DriveType.Network;

    static VolumePath Split(string dos, string? relative, string tail)
    {
        if (dos.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) { dos = @"\\" + dos[8..]; relative = null; }
        else if (dos.StartsWith(@"\\?\", StringComparison.Ordinal)) dos = dos[4..];
        // The difference between both forms is the mount point: a drive letter, or a folder where a volume is mounted.
        var volume = relative is not null && dos.EndsWith(relative, StringComparison.Ordinal) ? dos[..^relative.Length] : Path.GetPathRoot(dos) ?? dos;
        volume = volume.TrimEnd('\\');
        var rest = dos.Length > volume.Length ? dos[volume.Length..].TrimEnd('\\') : "";
        return new(volume + "\\", rest + tail);
    }
}
