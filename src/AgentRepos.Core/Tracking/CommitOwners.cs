using AgentRepos.Core.Git;
using AgentRepos.Core.Model;

namespace AgentRepos.Core.Tracking;

/// <param name="ConversationId">Null when only the commit itself tells the agent.</param>
internal sealed record CommitOwner(string Agent, long? ConversationId);

/// <summary>
/// The commits that are on no local branch, as a graph with indexes instead of hashes, and the agent of each commit where it is known.
/// </summary>
internal sealed class CommitOwners
{
    readonly IReadOnlyList<CommitInfo> _commits;
    readonly Dictionary<string, int> _index;
    readonly int[][] _parents;
    readonly CommitOwner?[] _owner;
    readonly int[] _seen;
    readonly Stack<int> _stack = new();
    int _walk;

    public CommitOwners(RepoSnapshot snapshot, IReadOnlyList<CommitInfo> commits, RepoFolders folders, IEvidenceStore store)
    {
        _commits = commits;
        _index = new(commits.Count, StringComparer.Ordinal);
        for (int i = 0; i < commits.Count; i++) _index.TryAdd(commits[i].Oid, i);
        _parents = new int[commits.Count][];
        for (int i = 0; i < commits.Count; i++) _parents[i] = [.. commits[i].Parents.Select(p => _index.GetValueOrDefault(p, -1)).Where(p => p >= 0)];
        _owner = new CommitOwner?[commits.Count];
        _seen = new int[commits.Count];
        if (commits.Count == 0) return;

        // 1. git's own output in a tool result. A short hash can fit a commit of another repository, so the time must fit too.
        foreach (var g in store.GetCommitClaims([.. _index.Keys]).GroupBy(c => c.Sha))
            if (_index.TryGetValue(g.Key, out int i) && g.Where(c => Fits(c, commits[i])).MinBy(c => c.At ?? DateTimeOffset.MaxValue) is { } claim) _owner[i] = new(claim.Agent, claim.ConversationId);

        // 2. A "Co-authored-by" line of an agent.
        for (int i = 0; i < commits.Count; i++) if (_owner[i] is null && AgentOfTrailer(commits[i].CoAuthors) is { } t) _owner[i] = new(t, null);

        // 3. A "git commit" command in this repository that ran at the time of the commit.
        var open = Enumerable.Range(0, commits.Count).Where(i => _owner[i] is null).ToList();
        if (open.Count == 0) return;
        var calls = new List<TimedAction>();
        foreach (var (from, to) in Periods(open.SelectMany(i => (long[])[Ms(commits[i].CommittedAt), Ms(commits[i].AuthoredAt)])))
            foreach (var row in store.GetCommitActions(At(from - TimedAction.MaxWindow), At(to + 2000)))
                if (row is { Verb: GitVerb.Commit, Succeeded: not false } && new TimedAction(row, folders) is { Place: Place.Here, Start: not null, IsLong: false } call) calls.Add(call);
        calls.Sort((a, b) => a.Start!.Value.CompareTo(b.Start!.Value));
        if (calls.Count == 0) return;
        var inWorktree = new Dictionary<string, (long Since, HashSet<int> Commits)>(StringComparer.Ordinal);
        foreach (var w in snapshot.Worktrees) inWorktree[w.Id] = (w is { CreatedSource: DateSource.Reflog or DateSource.WorktreeFolder, CreatedAt: { } made } ? Ms(made) : 0, [.. Reachable(w.Head)]);
        // Rebase and cherry-pick keep the author time, so it is tested when the commit time gives nothing.
        foreach (int i in open) _owner[i] = ByTime(i, Ms(commits[i].CommittedAt)) ?? ByTime(i, Ms(commits[i].AuthoredAt));

        CommitOwner? ByTime(int commit, long t)
        {
            int best = 0; TimedAction? found = null; bool unclear = false; bool? elsewhere = null;
            for (int k = RepoCommands.FirstAfter(calls, t + 2000) - 1; k >= 0 && calls[k].Start >= t - TimedAction.MaxWindow - 2000; k--)
            {
                var a = calls[k];
                if (!a.Spans(t)) continue;
                // Agents and the user commit in several worktrees at the same time. The worktree that has the commit wins. When it is not the one of this
                // command, somebody else made the commit. A worktree that is newer than the commit only got it later.
                bool here = a.WorktreeId is { } w && inWorktree.TryGetValue(w, out var its) && its.Commits.Contains(commit);
                if (!here && !a.IsFolderUnsure && (a.WorktreeId is not null || a.Row.EndedAt is null) && (elsewhere ??= inWorktree.Values.Any(x => x.Since <= t + 5000 && x.Commits.Contains(commit)))) continue;
                int rank = here ? 3 : a.WorktreeId is null || a.IsFolderUnsure ? 2 : 1;
                if (rank > best) { best = rank; found = a; unclear = false; }
                else if (rank == best && found!.Row.Agent != a.Row.Agent) unclear = true;
            }
            return found is null || unclear ? null : new(found.Row.Agent, found.Row.ConversationId);
        }
    }

    /// <summary>One old commit must not lead to a query over all years. Times with a gap of more than some hours are separate periods.</summary>
    internal static List<(long From, long To)> Periods(IEnumerable<long> times)
    {
        const long Gap = 6 * 3_600_000;
        var l = new List<(long From, long To)>();
        foreach (long t in times.Order())
            if (l.Count > 0 && t - l[^1].To <= Gap) l[^1] = (l[^1].From, t); else l.Add((t, t));
        return l;
    }

    static bool Fits(CommitClaimRow c, CommitInfo x)
    {
        // Cursor has no times for single commands.
        if (c.At is not { } at || c.Agent == AgentIds.Cursor) return true;
        long t = Ms(at);
        return Near(Ms(x.CommittedAt)) || Near(Ms(x.AuthoredAt));
        bool Near(long made) => t >= made - 60_000 && t <= made + 3_600_000;
    }

    static long Ms(DateTimeOffset t) => Math.Max(0, t.ToUnixTimeMilliseconds());
    static DateTimeOffset At(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(Math.Max(0, ms));

    public CommitInfo this[int i] => _commits[i];
    public CommitOwner? OwnerOf(int i) => _owner[i];

    /// <summary>Indexes of all open commits that a tip has.</summary>
    public List<int> Reachable(string tip)
    {
        var l = new List<int>();
        if (!_index.TryGetValue(tip, out int start)) return l;
        _walk++;
        _seen[start] = _walk; _stack.Push(start);
        while (_stack.TryPop(out int c))
        {
            l.Add(c);
            foreach (int p in _parents[c]) if (_seen[p] != _walk) { _seen[p] = _walk; _stack.Push(p); }
        }
        return l;
    }

    /// <summary>Agents that commit with an author name of their own.</summary>
    internal static string? AgentOfAuthor(string name) => name.Trim().ToLowerInvariant() switch
    {
        "google-labs-jules[bot]" => AgentIds.Jules,
        "cursor agent" or "cursoragent" => AgentIds.Cursor,
        "copilot-swe-agent[bot]" or "copilot" => AgentIds.Copilot,
        "claude" or "claude[bot]" => AgentIds.Claude,
        "codex" or "chatgpt-codex-connector[bot]" => AgentIds.Codex,
        _ => null
    };

    internal static string? AgentOfTrailer(string? coAuthors)
    {
        if (string.IsNullOrEmpty(coAuthors)) return null;
        foreach (var part in coAuthors.Split(['\n', ';', ',', (char)31], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var p = part.StartsWith("Co-authored-by:", StringComparison.OrdinalIgnoreCase) ? part[15..].Trim() : part;
            int lt = p.IndexOf('<');
            var name = lt < 0 ? p : p[..lt];
            if (AgentOfAuthor(name) is { } known) return known;
            // For other names only the address of the vendor is a proof. Claude is also a first name.
            if (p.Contains("@anthropic.com", StringComparison.OrdinalIgnoreCase)) return AgentIds.Claude;
            if (p.Contains("@cursor.com", StringComparison.OrdinalIgnoreCase)) return AgentIds.Cursor;
            if (p.Contains("@openai.com", StringComparison.OrdinalIgnoreCase)) return AgentIds.Codex;
        }
        return null;
    }
}
