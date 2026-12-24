using System.Globalization;
using AgentRepos.Core.Engine;
using AgentRepos.Core.Model;
using AgentRepos.Core.Storage;
using AgentRepos.Core.Tracking;

namespace AgentRepos.AppParts;

/// <param name="Left">For example "62 % left".</param>
/// <param name="Value">0 to 100, or null when nobody knows it.</param>
public sealed record QuotaRow(string Label, string Left, double? Value, bool Expired, string When, string Tip)
{
    public bool HasValue => Value is not null;
    public bool Known => !Expired;
    public double Bar => Value ?? 0;
    public bool Low => Value <= 15;
    public string BarName => Label + " left";
}

/// <param name="Reading">What the program reads now, or null.</param>
/// <param name="Note">Why there are no numbers, or no quota.</param>
public sealed record AgentRow(string Agent, string Name, string State, bool Working, string? StateTip, string? Reading, string? Error, AgentNumbers? Numbers, string? Note, string? NoteTip)
{
    public bool Idle => !Working;
    public bool IsReading => Reading is not null;
    public bool HasError => Error is not null;
    public bool HasNumbers => Numbers is not null;
    public bool HasNote => Note is not null;
}

/// <param name="Tokens">Null when the agent does not record them.</param>
public sealed record AgentNumbers(string Chats7Days, string Chats, string? Tokens7Days, string? Tokens, string Tip) { public bool NoTokens => Tokens is null; }

/// <summary>The texts of an agent card.</summary>
static class AgentTexts
{
    const int MaxSessions = 8;

    public static AgentRow Read(AgentStatus a)
    {
        int busy = a.Live.Count(l => l.Busy);
        var t = a.Totals;
        var (note, noteTip) = t is not null
            ? CurrentQuota(t).Any() ? (null, null) : ("Remaining quota: not available", t.Quota.Count == 0 ? "This agent does not store its limits on this computer." : "The last reading is from " + Format.Date(t.Quota.Max(q => q.AsOf)) + ". It says nothing about today.")
            : !a.Probe.Found || a.Error is not null && !a.Syncing ? (null, null)
            : (a.Syncing || a.LastSync is null ? "Reading the chats." : "No chats found.", (string?)null);
        return new(a.Agent, AgentIds.DisplayName(a.Agent),
            busy > 0 ? busy.ToString(CultureInfo.InvariantCulture) + " working now" : a.Live.Count > 0 ? ItemText.Count(a.Live.Count, "open session") + ", idle"
                : t is { LastActive: { } last } ? "Last active " + Format.Ago(last) : a.Probe.Found ? "No activity recorded" : "Not found on this computer",
            busy > 0, a.Live.Count > 0 ? Sessions(a.Live, busy) : t?.LastActive is { } at ? "Last active\n" + Format.Date(at) : null,
            a is { Syncing: true, Progress: { } p } ? $"Reading\n{p.Stage}{(p.Total > 0 ? $": {p.Done} of {p.Total}" : "")}" : null, a.Error is null ? null : "The last read failed: " + a.Error,
            t is null ? null : Numbers(t), note, noteTip);
    }

    static string Sessions(IReadOnlyList<LiveSession> live, int busy) => (busy > 0 ? $"{busy} working, {live.Count - busy} open and idle" : "Open sessions") + "\n"
        + string.Join("\n", live.OrderByDescending(l => l.Busy).ThenByDescending(l => l.UpdatedAt).Take(MaxSessions).Select(l => (l.Busy ? "● " : "") + (l.Title ?? "Chat without a title") + (l.Folder is null ? "" : " – " + l.Folder)))
        + (live.Count > MaxSessions ? $"\nand {live.Count - MaxSessions} more" : "");

    static AgentNumbers Numbers(AgentTotals t)
    {
        bool none = t.Tokens.IsZero;
        return new(Format.Number(t.ActiveLast7Days), Format.Number(t.Conversations), none ? null : Format.Short(t.TokensLast7Days.Total), none ? null : Format.Short(t.Tokens.Total),
            "Chats and tokens" + (t.Subagents > 0 ? $"\n{Format.Number(t.Subagents)} subagent runs are not counted as chats" : "")
            + (none ? $"\n{AgentIds.DisplayName(t.Agent)} does not record tokens on this computer" : $"\nTokens in 7 days: {Split(t.TokensLast7Days)}\nTokens in total: {Split(t.Tokens)}"
                + (t.TokensNotRecorded > 0 ? $"\n{Format.Number(t.TokensNotRecorded)} chats have no token record" : "")));
    }

    static string Split(TokenSum t) => $"{Format.Short(t.Output)} output, {Format.Short(t.Input)} new input, {Format.Short(t.CacheWrite)} written to cache, {Format.Short(t.CacheRead)} read from cache";

    /// <summary>A window that was reset long ago tells nothing about now. A window without a number is known only while its limit is reached.</summary>
    public static IEnumerable<QuotaReading> CurrentQuota(AgentTotals t) => t.Quota.Where(q => (q.UsedPercent is not null || q.LimitReached && !(q.ResetsAt < DateTimeOffset.Now)) && (q.ResetsAt is { } r ? r > DateTimeOffset.Now.AddHours(-12) : q.AsOf > DateTimeOffset.Now.AddDays(-7)));

    /// <summary>A reading can be old. After its reset time the percentage says nothing any more.</summary>
    public static QuotaRow Quota(QuotaReading q)
    {
        var tip = q.Label + (q.UsedPercent is { } u ? $"\n{Percent(u)} % used" : "") + (q.ResetsAt is { } at ? $"\nReset: {Format.Date(at)}{(q.ResetIsEstimated ? " (estimated from earlier weeks)" : "")}" : "")
            + $"\nRead from the files of the agent at {Format.Date(q.AsOf)}" + (q.Note is null ? "" : "\n" + q.Note);
        if (q.ResetsAt < DateTimeOffset.Now) return new(q.Label, "reset " + Format.Ago(q.ResetsAt), null, true, "No reading since the reset", tip);
        double? left = q.LimitReached ? 0 : q.UsedPercent is { } used ? Math.Clamp(100 - used, 0, 100) : null;
        return new(q.Label, q.LimitReached ? "Limit reached" : left is { } l ? Percent(l) + " % left" : "unknown", left, false,
            (q.ResetsAt is { } r ? "Resets " + (q.ResetIsEstimated ? "about " : "") + Format.Until(r) : "Reset time not known") + (DateTimeOffset.Now - q.AsOf > TimeSpan.FromMinutes(30) ? ", read " + Format.Ago(q.AsOf) : ""), tip);
    }

    static string Percent(double p) => p.ToString("0", CultureInfo.InvariantCulture);
}
