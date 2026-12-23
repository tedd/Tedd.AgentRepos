using System.Globalization;
using System.Text.Json;
using AgentRepos.Core.Model;

namespace AgentRepos.Core.Agents.Codex;

/// <summary>The rate limits of one snapshot. The length of a window names it: "primary" was five hours once and is a week now.</summary>
internal static class CodexQuota
{
    public static List<QuotaReading> Read(DateTimeOffset at, JsonElement limits)
    {
        var l = new List<QuotaReading>();
        bool reached = limits.Get("rate_limit_reached_type").ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);
        foreach (var name in (string[])["primary", "secondary"])
        {
            var w = limits.Get(name);
            if (w.Number("window_minutes") is not { } minutes || l.Any(x => x.Window == Key(minutes))) continue;
            double? used = w.Get("used_percent") is { ValueKind: JsonValueKind.Number } u ? Math.Clamp(u.GetDouble(), 0, 100) : null;
            l.Add(new(Key(minutes), Label(Key(minutes)), used, w.Number("resets_at") is { } s ? CodexSink.Time(s * 1000) : null, false, used >= 100 || reached && used is null, at, null));
        }
        return l;
    }

    static string Key(long minutes) => minutes switch { 10080 => "weekly", 300 => "five_hour", _ => "minutes_" + minutes.ToString(CultureInfo.InvariantCulture) };

    public static string Label(string key) => key switch
    {
        "weekly" => "Weekly",
        "five_hour" => "5 hours",
        _ when key.StartsWith("minutes_", StringComparison.Ordinal) && long.TryParse(key.AsSpan(8), CultureInfo.InvariantCulture, out long m) =>
            m % 1440 == 0 ? Count(m / 1440, "day") : m % 60 == 0 ? Count(m / 60, "hour") : Count(m, "minute"),
        _ => key
    };

    static string Count(long n, string unit) => n.ToString(CultureInfo.InvariantCulture) + " " + unit + (n == 1 ? "" : "s");
}
