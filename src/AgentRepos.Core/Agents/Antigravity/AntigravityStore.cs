using AgentRepos.Core.Model;

namespace AgentRepos.Core.Agents.Antigravity;

/// <summary>One data folder of Antigravity: the desktop app, the command line or the IDE.</summary>
sealed class AntigravityStore(string root)
{
    public string Root { get; } = root;
    public string Conversations { get; } = Path.Combine(root, "conversations");
    public string SummaryDb { get; } = Path.Combine(root, "conversation_summaries.db");
    public string Worktrees { get; } = Path.Combine(root, "worktrees");
    /// <summary>Has some ten thousand files. Open files in it only by their exact path.</summary>
    public string Brain { get; } = Path.Combine(root, "brain");
    public string Logs(string id) => Path.Combine(Brain, id, ".system_generated", "logs");
}

/// <summary>Database: all steps. Encrypted: a ".pb" file that only Antigravity can open. None: only the summary is left.</summary>
enum SourceKind { Database, Encrypted, None }

sealed record ConversationFile(string Id, string Path, SourceKind Kind);

/// <summary>
/// Length and write time of a file and of its write-ahead log. Taken before the file is opened, so that a change
/// during the read is seen by the next sync.
/// </summary>
readonly record struct FileStamp(long Size, long Ticks, long WalSize, long WalTicks)
{
    public static FileStamp Of(string path, bool database = true)
    {
        // FileInfo asks the file itself. A folder listing can be out of date for a file that another program holds open.
        var f = new FileInfo(path);
        if (!f.Exists) return default;
        var w = database ? new FileInfo(path + "-wal") : null;
        // The write time of an empty log has no meaning: every reader can change it.
        return w is { Exists: true, Length: > 0 }
            ? new(f.Length, f.LastWriteTimeUtc.Ticks, w.Length, w.LastWriteTimeUtc.Ticks)
            : new(f.Length, f.LastWriteTimeUtc.Ticks, 0, 0);
    }
}

/// <summary>How far a conversation is imported. Lives in <see cref="FileCursor"/>.</summary>
/// <param name="Trajectory">Id of the step list. A different id means a different conversation content.</param>
/// <param name="Last">Highest step index that was read.</param>
/// <param name="AnchorIdx">Highest finished step. Its creation time never changes, so it proves that the steps are still the same.</param>
/// <param name="Folders">Number of workspace folders that are already counted.</param>
/// <param name="Pending">Steps that were not finished when they were read. Antigravity updates these rows in place.</param>
sealed record ReadPosition(string Trajectory, int Last, int AnchorIdx, long AnchorMs, int Folders, int[] Pending)
{
    // Increase it when the reader extracts more than before. All conversations are then read again.
    const string Version = "1";
    public static readonly ReadPosition Start = new("", -1, -1, 0, 0, []);

    /// <param name="complete">False when more pieces follow. The size then never fits, so that the next sync goes on here.</param>
    public FileCursor ToCursor(string path, FileStamp s, bool complete) =>
        new(path, complete ? s.Size : -1, Last + 1, Trajectory, 0, "", s.Ticks, string.Join('|', Version, s.WalSize, s.WalTicks, AnchorIdx, AnchorMs, Folders, string.Join(',', Pending)));

    public static bool IsCurrent(FileCursor? c, FileStamp s) =>
        c is not null && c.Size == s.Size && c.LastWriteUtcTicks == s.Ticks && c.State is { } t && t.StartsWith($"{Version}|{s.WalSize}|{s.WalTicks}|", StringComparison.Ordinal);

    public static ReadPosition? From(FileCursor? c)
    {
        if (c?.State?.Split('|') is not { Length: 7 } p || p[0] != Version || c.Offset <= 0) return null;
        return int.TryParse(p[3], out var anchor) && long.TryParse(p[4], out var ms) && int.TryParse(p[5], out var folders)
            ? new(c.FileId, (int)c.Offset - 1, anchor, ms, folders, [.. p[6].Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse)])
            : null;
    }
}
