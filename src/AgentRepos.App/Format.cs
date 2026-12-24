using System.Globalization;
using AgentRepos.Core.Model;
using AgentRepos.Core.Tracking;

namespace AgentRepos.AppParts;

/// <summary>Numbers and times as text.</summary>
static class Format
{
    static readonly CultureInfo En = CultureInfo.GetCultureInfo("en-GB");

    public static string Number(long n) => n.ToString("N0", En);
    public static string Short(long n) => n switch
    {
        >= 1_000_000_000 => (n / 1e9).ToString(n >= 100_000_000_000 ? "0" : "0.0", En) + " B",
        >= 1_000_000 => (n / 1e6).ToString(n >= 100_000_000 ? "0" : "0.0", En) + " M",
        >= 10_000 => (n / 1e3).ToString("0", En) + " k",
        _ => Number(n)
    };

    public static string Ago(DateTimeOffset? at)
    {
        if (at is not { } t) return "unknown";
        var d = DateTimeOffset.Now - t;
        return d.TotalMinutes < 1 ? "just now" : d.TotalMinutes < 60 ? (int)d.TotalMinutes + " min ago" : d.TotalHours < 24 ? (int)d.TotalHours + " h ago"
            : d.TotalDays < 60 ? ItemText.Count((int)d.TotalDays, "day") + " ago" : d.TotalDays < 730 ? (int)(d.TotalDays / 30.4) + " months ago" : (int)(d.TotalDays / 365.25) + " years ago";
    }

    public static string Date(DateTimeOffset? at) => at is { } t ? t.ToLocalTime().ToString("d MMM yyyy HH:mm", En) : "unknown";
    public static string Time(DateTimeOffset at) => at.ToLocalTime().ToString("HH:mm", En);
    public static string Day(DateTimeOffset at)
    {
        var d = at.ToLocalTime().Date; var today = DateTime.Now.Date;
        return d == today ? "Today" : d == today.AddDays(-1) ? "Yesterday" : d.ToString(d.Year == today.Year ? "dddd d MMMM" : "dddd d MMMM yyyy", En);
    }

    /// <summary>For a quota reset: near times as a duration, later ones as weekday and time.</summary>
    public static string Until(DateTimeOffset at)
    {
        var d = at - DateTimeOffset.Now;
        if (d <= TimeSpan.Zero) return "now";
        if (d.TotalHours < 1) return "in " + Math.Max(1, (int)d.TotalMinutes) + " min";
        if (d.TotalHours < 12) return $"in {(int)d.TotalHours} h {d.Minutes} min";
        return at.ToLocalTime().ToString(d.TotalDays < 6.5 ? "ddd HH:mm" : "ddd d MMM HH:mm", En);
    }

    /// <summary>After a failed read the engine keeps the state from before. It is old, but better than nothing.</summary>
    public static bool HasData(RepoSnapshot s) => s.State == RepoState.Ok || s is { State: RepoState.Error, CommonDir.Length: > 0, Branches.Count: > 0 };

    // ---------- worktrees ----------

    /// <summary>A short name and the reason for a worktree whose folder cannot be read.</summary>
    public static (string Badge, string Text) Missing(WorktreeInfo w) => w.Missing switch
    {
        WorktreeMissing.NoGitFile => ("no .git file", "The folder has no .git file. Git tools do not show the files in it, and uncommitted work can be there."),
        WorktreeMissing.NotReachable => ("drive not there", "The drive is not there now. The state of the files is not known."),
        WorktreeMissing.NetworkPath => ("other computer", "The folder is on another computer. AgentRepos does not contact it, so the state of the files is not known."),
        _ => ("folder missing", "The folder was deleted or moved. Git still lists the worktree.")
    };

    /// <summary>The state of the files. What was not read is never told as clean.</summary>
    public static string Files(WorktreeInfo w) => !w.Exists ? Missing(w).Text
        : w.StatusError is { } e ? "The files cannot be read: " + e.Trim().TrimEnd('.') + "." + (w.Work is { } old ? $" Last known state, {Ago(old.ReadAt)}: {ItemText.WorkState(old)}." : "")
        : ItemText.WorkState(w.Work);

    /// <summary>"lib: 2 commits and 1 stash that no remote has".</summary>
    public static string Module(ModuleWork m) => m.Path + ": " + (m.Commits > 0 ? ItemText.Count(m.Commits, "commit") : "") + (m is { Commits: > 0, Stashes: > 0 } ? " and " : "")
        + (m.Stashes > 0 ? ItemText.Count(m.Stashes, "stash", "stashes") : "") + " that no remote has";

    /// <summary>The number can be unknown (zero). There is at least one commit.</summary>
    public static string DroppedTitle(int commits, string how = "removed by a reset or rebase") => ItemText.Count(Math.Max(1, commits), "commit") + " " + how;
    public static string Dropped(int commits) => commits < 2 ? "No branch, remote or tag has it. Git can delete it after some weeks." : "No branch, remote or tag has them. Git can delete them after some weeks.";

    /// <param name="set">The names in the setting. None of them is a branch now.</param>
    public static string Guessed(string branch, IReadOnlyList<string>? set = null) => (set is not { Count: > 0 } ? "" : set.Count == 1 ? $"The branch {set[0]} does not exist. " : $"The branches {ItemText.Join(set)} do not exist. ") + $"AgentRepos took {branch} as your local branch. Select yours.";

    /// <summary>What is known about the copy on the server. The app never asks the server.</summary>
    public static string RemoteCopy(BranchInfo b) => (b.RemoteCopyAt is { } at ? $"A fetch or push last wrote the remote copy on {Date(at)}." : "The commits were pushed or fetched.") + " AgentRepos does not know if the server still has them.";

    public static string DateSourceText(DateSource s) => s switch
    {
        DateSource.Reflog => "recorded by git", DateSource.WorktreeFolder => "time of the worktree folder", DateSource.AgentRecord => "from the record of the agent",
        DateSource.FirstSeen => "first seen by AgentRepos", _ => "git keeps the creation time for about 90 days"
    };
}
