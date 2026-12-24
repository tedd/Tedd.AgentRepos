namespace AgentRepos.Core.Git;

/// <summary>The commits that a branch or a detached HEAD moved away from, whatever moved it.</summary>
/// <param name="Left">The old ids of the log, the newest last. Most of them are in the history of the next one, and only git knows that.</param>
/// <param name="Since">The number of old ids before the last commit that was made there. After it the branch only moved.</param>
internal sealed record Trail(IReadOnlyList<string> Left, int Since);

/// <summary>
/// What the logs of one repository tell about its commits together: the log of a deleted branch is gone, but the log of a folder can still know that
/// one of its commits was made here. A message never proves that a commit is safe. It only tells where the commit came from.
/// </summary>
internal sealed class RepoLogs(string common)
{
    const string Checkout = "checkout: moving from ", FastForward = ": Fast-forward";
    readonly string[] _remotes = [.. GitFiles.ReadConfig(common, out _).Where(c => c is { Section: "remote", Sub.Length: > 0 }).Select(c => c.Sub + "/").Append("origin/").Append("refs/remotes/").Distinct()];

    /// <summary>Commits that were made on this computer.</summary>
    public HashSet<string> Made { get; } = new(StringComparer.Ordinal);
    /// <summary>Commits that a remote had when they came. Their history came with them.</summary>
    public HashSet<string> Received { get; } = new(StringComparer.Ordinal);
    /// <summary>Old and new id of each amend.</summary>
    public List<(string Old, string New)> Amended { get; } = [];
    /// <summary>The identities of this computer. git writes the committer into each line.</summary>
    public HashSet<string> Mails { get; } = new(StringComparer.OrdinalIgnoreCase);

    public bool IsForeign(string oid) => Received.Contains(oid) && !Made.Contains(oid);

    /// <param name="first">The line where the branch was born. A copied branch also has the log of the other one.</param>
    public Trail OfBranch(List<ReflogEntry> log, int first)
    {
        var left = new List<string>(); int since = 0;
        for (int i = 0; i < log.Count; i++)
        {
            bool made = Note(log[i]);
            if (i < first || !Moves(log[i])) continue;
            left.Add(log[i].OldOid);
            if (made) since = left.Count;
        }
        return new(left, since);
    }

    /// <summary>
    /// The parts of the log of a HEAD without a branch. For the other parts the log of the branch tells the same. A line "moving from" has the full id
    /// when HEAD was detached, else the name of the branch.
    /// </summary>
    /// <param name="detached">HEAD is detached now.</param>
    /// <param name="exists">Tells if a branch exists now. The log of a deleted branch is gone, so its commits stay in this trail.</param>
    public Trail OfHead(List<ReflogEntry> log, bool detached, Func<string, bool> exists)
    {
        var left = new List<string>(); int start = 0;
        foreach (var e in log)
        {
            Note(e);
            bool leaves = e.Message.StartsWith(Checkout, StringComparison.Ordinal);
            bool onBranch = leaves && e.Message[Checkout.Length..].Split(' ')[0] is var from && !(from is { Length: 40 or 64 } && from.All(char.IsAsciiHexDigit)) && exists(from);
            if (onBranch) left.RemoveRange(start, left.Count - start);
            else if (Moves(e)) left.Add(e.OldOid);
            if (leaves) start = left.Count;
        }
        if (!detached) left.RemoveRange(start, left.Count - start);
        return new(left, 0);
    }

    static bool Moves(ReflogEntry e) => e.OldOid.Length > 0 && !GitFiles.IsZero(e.OldOid) && e.OldOid != e.NewOid;

    /// <summary>True: the line is about a new commit.</summary>
    bool Note(ReflogEntry e)
    {
        if (e.Mail.Length > 0) Mails.Add(e.Mail);
        if (e.OldOid == e.NewOid || GitFiles.IsZero(e.NewOid)) return false;
        if (IsFromRemote(e.Message)) { Received.Add(e.NewOid); return false; }
        if (!IsNew(e)) return false;
        Made.Add(e.NewOid);
        if (e.Message.StartsWith("commit (amend)", StringComparison.Ordinal)) Amended.Add((e.OldOid, e.NewOid));
        return true;
    }

    /// <summary>A rebase that keeps no commit ends on the commit that it names. "git update-ref" writes no message, and then the commit existed before.</summary>
    static bool IsNew(ReflogEntry e) => GitFiles.OnlyMoves(e.Message) ? e.Message.LastIndexOf(" onto ", StringComparison.Ordinal) is > 0 and var i && e.Message[(i + 6)..] != e.NewOid
        : e.Message.Length > 0 && !e.Message.StartsWith("branch: Created from", StringComparison.Ordinal) && !e.Message.StartsWith("checkout", StringComparison.Ordinal)
            && !e.Message.Contains("(start): ", StringComparison.Ordinal) && !e.Message.Contains("(abort): ", StringComparison.Ordinal);

    bool IsFromRemote(string m)
    {
        bool Starts(string s) => m.StartsWith(s, StringComparison.Ordinal);
        // "." is this repository
        if (Starts("clone") || Starts("fetch") && !Starts("fetch . ") || Starts("pull") && !Starts("pull . ") && m.EndsWith(FastForward, StringComparison.Ordinal)) return true;
        const string start = "(start): checkout ";
        var target = Starts(Checkout) && m.LastIndexOf(" to ", StringComparison.Ordinal) is > 0 and var i ? m[(i + 4)..] : Starts("branch: Created from ") ? m[21..] : Starts("branch: Reset to ") ? m[17..] : Starts("reset: moving to ") ? m[17..]
            : Starts("merge ") && m.EndsWith(FastForward, StringComparison.Ordinal) ? m[6..^FastForward.Length] : m.IndexOf(start, StringComparison.Ordinal) is > 0 and var s ? m[(s + start.Length)..] : "";
        return target == "FETCH_HEAD" || _remotes.Any(r => target.StartsWith(r, StringComparison.Ordinal));
    }
}
