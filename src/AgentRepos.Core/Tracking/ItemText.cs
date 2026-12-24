using System.Globalization;
using AgentRepos.Core.Model;

namespace AgentRepos.Core.Tracking;

/// <summary>Short texts that the window, the to-do list and the pop-ups share. Always English, independent of the Windows language.</summary>
public static class ItemText
{
    public const string NoRecord = "No agent record found", MainCheckout = "Main checkout";

    // ---------- numbers and times ----------

    /// <summary>"1 commit", "2 commits", "1,200 commits".</summary>
    public static string Count(int n, string one, string? many = null) =>
        n.ToString("#,0", CultureInfo.InvariantCulture) + " " + (n == 1 ? one : many ?? one + "s");

    /// <summary>"just now", "5 minutes ago", "12 days ago". Rounds down.</summary>
    public static string Age(DateTimeOffset? at, DateTimeOffset now)
    {
        if (at is not { } t) return "at an unknown time";
        var d = now - t;
        // Clocks of two computers differ a little. A larger difference is a wrong date and must not look new.
        if (d < TimeSpan.FromDays(-1)) return "at a time in the future";
        if (d < TimeSpan.FromMinutes(1)) return "just now";
        if (d < TimeSpan.FromHours(1)) return Count((int)d.TotalMinutes, "minute") + " ago";
        if (d < TimeSpan.FromDays(1)) return Count((int)d.TotalHours, "hour") + " ago";
        int months = (int)(d.TotalDays / 30.4375);
        return months < 2 ? Count((int)d.TotalDays, "day") + " ago" : months < 24 ? Count(months, "month") + " ago" : Count(months / 12, "year") + " ago";
    }

    /// <summary>"14 Dec 2026 13:53" in the local time zone.</summary>
    public static string Date(DateTimeOffset at, TimeZoneInfo? zone = null) =>
        TimeZoneInfo.ConvertTime(at, zone ?? TimeZoneInfo.Local).ToString("d MMM yyyy HH:mm", CultureInfo.InvariantCulture);

    // ---------- branches and worktrees ----------

    /// <summary>
    /// Commits of the branch itself that no remote has. <see cref="BranchInfo.Unpushed"/> also counts unpushed commits of the
    /// local branch below it, so it can be larger than the number of commits that the branch adds.
    /// </summary>
    public static int OwnUnpushed(BranchInfo b) => b.Ahead > 0 ? Math.Min(b.Ahead, b.Unpushed) : b.Unpushed;

    /// <param name="primary">Name of the primary local branch, for the text about conflicts.</param>
    public static string BranchState(BranchInfo b, string? primary = null)
    {
        string into = (b.MergedInto ?? primary) is { Length: > 0 } m ? " into " + m : "";
        return (b.Merge switch
        {
            MergeState.Checking => "Checking if it is merged",
            MergeState.Integration => "Local branch" + (b.Unpushed > 0 ? ", " + Count(b.Unpushed, "commit") + " not pushed" : ""),
            MergeState.Merged => "Merged" + into,
            MergeState.MergedByRebase => "Merged by rebase" + into,
            MergeState.MergedBySquash => "Merged by squash" + into,
            MergeState.MergedEarlier => "Merged earlier" + into,
            MergeState.NoCommits => "No own commits",
            MergeState.Unrelated => "No common history with " + (primary ?? "the local branches") + ", " + CommitState(b),
            _ => "Not merged, " + CommitState(b) + (b.Conflicts == true ? ", conflicts with " + (primary ?? "the local branch") : "")
        }) + (b.DroppedTip is null ? "" : ", a reset or rebase removed " + Count(Math.Max(1, b.DroppedCommits), "commit"));
    }

    static string CommitState(BranchInfo b)
    {
        int local = OwnUnpushed(b), all = Math.Max(b.Ahead, local);
        return local == 0 ? (all == 0 ? "all commits pushed" : Count(all, "commit") + ", " + (all == 1 ? "pushed" : "all pushed"))
            : local == all ? Count(local, "commit") + " only on this computer"
            : Count(all, "commit") + ", " + local.ToString(CultureInfo.InvariantCulture) + " only on this computer";
    }

    /// <summary>"2 staged, 5 modified, 1 new file".</summary>
    public static string WorkState(WorkingState? w)
    {
        if (w is null) return "Not read yet";
        if (!w.IsDirty) return "No uncommitted changes";
        var parts = new List<string>();
        if (w.Conflicted > 0) parts.Add(Count(w.Conflicted, "conflict"));
        if (w.Staged > 0) parts.Add(Number(w.Staged) + " staged");
        if (w.Modified > 0) parts.Add(Number(w.Modified) + " modified");
        if (w.Deleted > 0) parts.Add(Number(w.Deleted) + " deleted");
        if (w.Untracked > 0) parts.Add(Count(w.Untracked, "new file"));
        return parts.Count > 0 ? string.Join(", ", parts) : Count(w.Total, "changed file");
    }

    static string Number(int n) => n.ToString("#,0", CultureInfo.InvariantCulture);

    /// <summary>"Merge in progress", or an empty text.</summary>
    public static string Operation(GitOperation o) => o switch
    {
        GitOperation.Merge => "Merge in progress",
        GitOperation.Rebase => "Rebase in progress",
        GitOperation.CherryPick => "Cherry-pick in progress",
        GitOperation.Revert => "Revert in progress",
        GitOperation.Bisect => "Bisect in progress",
        _ => ""
    };

    /// <summary>
    /// Worktree id to the part of its path that identifies it. Many worktree folders have the same last name, the name of the
    /// repository. "D:\work\speed\App" and "D:\work\speed\base\App" give "speed" and "speed/base".
    /// </summary>
    public static IReadOnlyDictionary<string, string> WorktreeTitles(RepoSnapshot s)
    {
        var titles = new Dictionary<string, string>(StringComparer.Ordinal);
        string[] Split(string p) => (PathNorm.Native(p) is { Length: > 0 } n ? n : p).Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        var repo = Split(s.Path).LastOrDefault();
        var items = new List<(string Id, string[] Parts, int From)>();
        var children = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var w in s.Worktrees)
        {
            if (w.IsMain) { titles[w.Id] = MainCheckout; continue; }
            var p = Split(w.Path);
            if (p.Length > 2 && string.Equals(p[^1], repo, StringComparison.OrdinalIgnoreCase)) p = p[..^1];
            if (p.Length == 0) { titles[w.Id] = w.Id; continue; }
            items.Add((w.Id, p, p.Length - 1));
            for (int i = 1; i < p.Length; i++)
            {
                var folder = string.Join('/', p[..i]);
                if (!children.TryGetValue(folder, out var c)) children[folder] = c = new(StringComparer.OrdinalIgnoreCase);
                c.Add(p[i]);
            }
        }
        // A folder that holds several worktrees, such as ".claude\worktrees", does not identify one. The title starts below it. A drive does not count.
        for (int k = 0; k < items.Count; k++)
        {
            var (id, p, from) = items[k];
            for (int i = p.Length - 1; i > 1; i--) if (children[string.Join('/', p[..i])].Count > 1) { from = i; break; }
            // The same for the folder of an agent: ".cursor\worktrees\<repository>\x" is "x", also when the other worktrees are somewhere else.
            int holder = Array.FindLastIndex(p, p.Length - 2, x => x.Equals("worktrees", StringComparison.OrdinalIgnoreCase));
            if (holder >= 0) from = Math.Max(from, holder + (holder < p.Length - 2 && string.Equals(p[holder + 1], repo, StringComparison.OrdinalIgnoreCase) ? 2 : 1));
            items[k] = (id, p, from);
        }
        string Title((string Id, string[] Parts, int From) x) => string.Join('/', x.Parts[x.From..]);
        for (bool again = true; again;)
        {
            again = false;
            foreach (var same in items.Select((x, i) => (Title: Title(x), i)).GroupBy(x => x.Title, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).ToList())
                foreach (var (_, i) in same) if (items[i].From > 0) { items[i] = items[i] with { From = items[i].From - 1 }; again = true; }
        }
        foreach (var x in items) titles[x.Id] = Title(x);
        return titles;
    }

    /// <summary>Last folder of a path. When that is only the name of the repository, the folder above it.</summary>
    internal static string FolderTitle(string path, string repoFolder)
    {
        var p = path.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        return p.Length == 0 ? path : p.Length > 2 && string.Equals(p[^1], repoFolder, StringComparison.OrdinalIgnoreCase) ? p[^2] : p[^1];
    }

    // ---------- agents ----------

    /// <summary>
    /// One label by level: "Created by Claude", "Probably Codex", "Possibly Cursor", "Codex or Jules", "No agent record found".
    /// It never names the user, because there is no positive sign of manual work.
    /// </summary>
    public static string Creator(ItemAttribution a)
    {
        if (a.Creator is not { Level: > ClaimLevel.Unknown } c) return Workers(a) ?? NoRecord;
        var name = AgentIds.DisplayName(c.Agent);
        if (a.RunnerUp is { } r) return name + " or " + AgentIds.DisplayName(r.Agent);
        return c.Level switch { ClaimLevel.Certain => "Created by ", ClaimLevel.Probable => "Probably ", _ => "Possibly " } + name;
    }

    /// <summary>The longer form for a tooltip: "Probably created by Codex, 14 Dec 2026 13:53".</summary>
    public static string CreatorTooltip(ItemAttribution a, TimeZoneInfo? zone = null)
    {
        if (a.Creator is not { Level: > ClaimLevel.Unknown } c) return Workers(a) ?? NoRecord;
        var name = AgentIds.DisplayName(c.Agent);
        var text = a.RunnerUp is { } r ? "Created by " + name + " or " + AgentIds.DisplayName(r.Agent)
            : c.Level switch { ClaimLevel.Certain => "Created by ", ClaimLevel.Probable => "Probably created by ", _ => "Possibly created by " } + name;
        return c.At is { } at ? text + ", " + Date(at, zone) : text;
    }

    /// <summary>"Worked on by Claude and Codex", or null when no agent changed the item.</summary>
    static string? Workers(ItemAttribution a)
    {
        var names = a.Contributors.Where(c => c.Commits + c.Edits > 0).Select(c => AgentIds.DisplayName(c.Agent)).Distinct().ToList();
        return names.Count == 0 ? null : "Worked on by " + Join(names);
    }

    /// <summary>"Claude made 3 commits and 12 edits", "Codex had a session here".</summary>
    public static string Contribution(Contributor c)
    {
        var parts = new List<string>();
        if (c.Commits > 0) parts.Add(Count(c.Commits, "commit"));
        if (c.Edits > 0) parts.Add(Count(c.Edits, "edit"));
        return AgentIds.DisplayName(c.Agent) + (parts.Count == 0 ? " had a session here" : " made " + Join(parts));
    }

    internal static string Join(IReadOnlyList<string> x) => x.Count switch { 0 => "", 1 => x[0], _ => string.Join(", ", x.Take(x.Count - 1)) + " and " + x[^1] };

    /// <summary>Enough of a commit id to find the commit.</summary>
    internal static string ShortId(string oid) => oid.Length > 10 ? oid[..10] : oid;

    internal static string Cut(string s, int max) => s.Length <= max ? s : s[..(max - 1)].TrimEnd() + "…";
}
