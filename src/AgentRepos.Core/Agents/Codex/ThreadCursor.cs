using System.Globalization;
using AgentRepos.Core.Model;

namespace AgentRepos.Core.Agents.Codex;

/// <summary>What the index has of one thread. Stored as a cursor with the path "thread:(id)", together with the records.</summary>
internal sealed record ThreadCursor(string Id)
{
    public const string Prefix = "thread:";
    /// <summary>Marks a thread that is not in the history database, so its items come from the rollout file.</summary>
    public const string FilePrefix = "file:";

    /// <summary>Id under which the imported items are stored. Empty when nothing was imported.</summary>
    public string Storage { get; init; } = "";
    /// <summary>State of the history when all items were imported. -1 while the import is not complete.</summary>
    public long Bytes { get; init; } = -1;
    public string Revision { get; init; } = "";
    /// <summary>The next item ordinal to read, in this part of a split thread.</summary>
    public long Ordinal { get; init; }
    public int Part { get; init; }
    public int Parts { get; init; } = 1;
    /// <summary>Items below this ordinal were complete at the end of an earlier import, except the ones in <see cref="Open"/>.</summary>
    public long Done { get; init; }
    public string LastTurn { get; init; } = "";
    public string LastItem { get; init; } = "";
    /// <summary>Items that were still running when they were read.</summary>
    public IReadOnlyCollection<string> Open { get; init; } = [];
    public string Fingerprint { get; init; } = "";
    /// <summary>Length of the rollout up to which tokens were counted.</summary>
    public long TokenBytes { get; init; } = -1;
    public string? StartBranch { get; init; }

    public FileCursor ToCursor() => new(Prefix + Id, Bytes, Ordinal, Storage, 0, Revision, 0,
        string.Join('\t', Part, Parts, Done, LastTurn, LastItem, Fingerprint, TokenBytes, StartBranch, string.Join('\n', Open)));

    public static ThreadCursor Parse(FileCursor c)
    {
        var r = new ThreadCursor(c.Path[Prefix.Length..]);
        if (c.State?.Split('\t') is not { Length: 9 } p) return r;
        long N(int i) => long.TryParse(p[i], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long v) ? v : 0;
        return r with
        {
            Storage = c.FileId, Bytes = c.Size, Revision = c.HeadHash, Ordinal = c.Offset, Part = (int)N(0), Parts = (int)N(1), Done = N(2), LastTurn = p[3], LastItem = p[4],
            Fingerprint = p[5], TokenBytes = N(6), StartBranch = p[7].Length == 0 ? null : p[7], Open = p[8].Length == 0 ? [] : p[8].Split('\n')
        };
    }
}
