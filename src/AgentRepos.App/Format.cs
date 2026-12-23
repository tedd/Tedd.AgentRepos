using System.Globalization;
using AgentRepos.Core.Model;
using AgentRepos.Core.Tracking;

namespace AgentRepos.App;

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

    public static string DateSourceText(DateSource s) => s switch
    {
        DateSource.Reflog => "recorded by git", DateSource.WorktreeFolder => "time of the worktree folder", DateSource.AgentRecord => "from the record of the agent",
        DateSource.FirstSeen => "first seen by AgentRepos", _ => "git keeps the creation time for about 90 days"
    };
}
