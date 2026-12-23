using System.Globalization;
using System.Text.RegularExpressions;

namespace AgentRepos.Core.Agents.Cursor;

/// <summary>Takes the words of the user out of what Cursor sent to the model.</summary>
internal static partial class HumanText
{
    const string Open = "<user_query>", Close = "</user_query>";

    [GeneratedRegex(@"<timestamp>\w+, (?<m>[A-Z][a-z]{2})[a-z]* (?<d>\d{1,2}), (?<y>\d{4}), (?<h>\d{1,2}):(?<i>\d\d) (?<p>[AP]M)(?: \(UTC(?:(?<s>[+-])(?<oh>\d{1,2})(?::(?<om>\d\d))?)?\))?\s*</timestamp>")]
    private static partial Regex Stamp();

    /// <summary>
    /// The part of a transcript text that a person wrote, or null. A tag marks it. The database keeps the injected text apart, so this is not for bubbles.
    /// </summary>
    public static string? Clean(string text)
    {
        int a = text.IndexOf(Open, StringComparison.Ordinal);
        if (a < 0) return text.AsSpan().TrimStart().StartsWith("<", StringComparison.Ordinal) && InjectedBlock().IsMatch(text) ? null : NullIfBlank(text);
        // Cursor wraps its own instruction in the same tag after a background task ended.
        if (text.AsSpan(0, a).Contains("<system_notification>", StringComparison.Ordinal)) return null;
        int start = a + Open.Length, end = text.LastIndexOf(Close, StringComparison.Ordinal);
        return NullIfBlank(end >= start ? text[start..end] : text[start..]);
    }

    [GeneratedRegex(@"^\s*<(timestamp|system_notification|system_reminder|available_subagent_types|available_subagent_models|dynamic_tools|attached_files|open_and_recently_viewed_files|user_info|git_status|rules|agent_transcripts|agent_skills)>")]
    private static partial Regex InjectedBlock();

    static string? NullIfBlank(string s) => s.Trim() is { Length: > 0 } t ? t : null;

    /// <summary>The only time in a transcript: "Monday, Sep 28, 2026, 3:14 PM (UTC+2)" before the text of the user. To the minute.</summary>
    public static DateTimeOffset? TimeOf(string text)
    {
        if (!text.Contains("<timestamp>", StringComparison.Ordinal) || Stamp().Match(text) is not { Success: true } m) return null;
        int N(string g) => m.Groups[g].Success ? int.Parse(m.Groups[g].ValueSpan, CultureInfo.InvariantCulture) : 0;
        int month = Array.IndexOf(CultureInfo.InvariantCulture.DateTimeFormat.AbbreviatedMonthNames, m.Groups["m"].Value) + 1;
        try
        {
            var offset = new TimeSpan(N("oh"), N("om"), 0);
            return new DateTimeOffset(N("y"), month, N("d"), N("h") % 12 + (m.Groups["p"].Value == "PM" ? 12 : 0), N("i"), 0, m.Groups["s"].Value == "-" ? -offset : offset).ToUniversalTime();
        }
        catch (ArgumentException) { return null; }
    }
}
