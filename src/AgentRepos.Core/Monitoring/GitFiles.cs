using AgentRepos.Core.Git;

namespace AgentRepos.Core.Monitoring;

/// <summary>
/// What a change of one entry directly in a git folder means. Used for &lt;common&gt; and for &lt;common&gt;/worktrees/&lt;id&gt;.
/// Names that are not in the list (*.lock, COMMIT_EDITMSG, ORIG_HEAD, MERGE_MSG, objects, logs, ...) mean nothing.
/// </summary>
internal static class GitFiles
{
    const RefreshParts R = RefreshParts.Refs, W = RefreshParts.Worktrees, S = RefreshParts.Status;

    static readonly (string Name, RefreshParts Parts)[] s_known =
    [
        ("HEAD", W | R | S), ("index", S), ("packed-refs", R), ("config", R), ("FETCH_HEAD", R), ("shallow", R),
        ("MERGE_HEAD", W | S), ("CHERRY_PICK_HEAD", W | S), ("REVERT_HEAD", W | S), ("BISECT_LOG", W | S), ("rebase-merge", W | S), ("rebase-apply", W | S),
        ("locked", W), ("gitdir", W), ("worktrees", W | R)
    ];

    /// <summary>For a change whose file is not known.</summary>
    public const RefreshParts Any = W | R | S;

    public static RefreshParts PartsOf(ReadOnlySpan<char> name)
    {
        foreach (var (n, parts) in s_known) if (name.Equals(n, StringComparison.OrdinalIgnoreCase)) return parts;
        return RefreshParts.None;
    }

    /// <summary>One number per known entry, 0 when it does not exist. Null when the folder is gone.</summary>
    /// <remarks>Git replaces these files by rename, thus the id changes with each write. Size and time cover programs that write in place.</remarks>
    public static long[]? Stamp(string folder)
    {
        var stamps = new long[s_known.Length];
        return UsnNative.ListFolder(folder, (name, id, size, written, isFolder) =>
        {
            for (int i = 0; i < s_known.Length; i++)
                if (name.Equals(s_known[i].Name, StringComparison.OrdinalIgnoreCase))
                    stamps[i] = (long)(isFolder ? id.GetHashCode() : HashCode.Combine(id, size, written)) * 2 + 1; // never 0
        }) ? stamps : null;
    }

    public static RefreshParts Compare(long[] before, long[] after)
    {
        var parts = RefreshParts.None;
        for (int i = 0; i < s_known.Length; i++) if (before[i] != after[i]) parts |= s_known[i].Parts;
        return parts;
    }
}
