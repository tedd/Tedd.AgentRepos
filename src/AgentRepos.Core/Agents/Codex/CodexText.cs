using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentRepos.Core.Agents.Codex;

/// <param name="User">What the person wrote or said. Null when nothing of the text is from a person.</param>
/// <param name="Notice">A line for the reader of the conversation. It is not searched.</param>
internal readonly record struct UserText(string? User, string? Notice);

/// <summary>
/// Codex puts context around the text of the user: file lists, browser state, automations, voice. Only wrappers that are
/// known and that start the text are removed. A general removal of tags would damage code and stack traces.
/// </summary>
internal static partial class CodexText
{
    [GeneratedRegex(@"\A<in-app-browser-context[^>]*>.*?</in-app-browser-context>\s*", RegexOptions.Singleline)] private static partial Regex Browser();
    [GeneratedRegex(@"^## My request(?: for Codex)?:[ \t]*\r?$", RegexOptions.Multiline)] private static partial Regex Request();
    [GeneratedRegex("""\A\s*"?[^"\n]*?\b(?:pwsh|powershell|cmd|bash|zsh|sh)(?:\.exe)?"?\s+(?:-\w+\s+)*(?:/[cC]\s+)?(?<q>['"])(?<c>.*)\k<q>\s*\z""", RegexOptions.Singleline)] private static partial Regex Shell();

    [GeneratedRegex("""(?<=\bhttps?://)[^/\s@'"?#]+@""", RegexOptions.IgnoreCase)] private static partial Regex Login();

    static readonly string[] ContextHeaders = ["# Files mentioned by the user:", "# Files pasted by the user:", "# Context from my IDE setup:", "# In app browser:", "## Referenced ChatGPT conversation:"];

    /// <param name="hasTranscript">The spoken words of this conversation are stored on their own, so do not repeat them.</param>
    public static UserText Parse(string text, bool hasTranscript = false)
    {
        var s = text.Trim();
        if (s.Length == 0) return default;
        if (s[0] == '<')
        {
            if (Is(s, "<heartbeat>")) return new(null, "A scheduled automation started this turn.");
            if (Is(s, "<send_user_message_question_reply>")) return new(Answers(Inner(s, "send_user_message_question_reply")), null);
            if (Is(s, "<codex_delegation>")) return new(null, Inner(s, "input") is { Length: > 0 } i ? "Message from another Codex conversation: " + i : null);
            if (Is(s, "<realtime_delegation>")) return Voice(s, hasTranscript);
        }
        var rest = Browser().Replace(s, "", 1);
        bool wrapped = rest.Length != s.Length;
        foreach (var h in ContextHeaders) wrapped |= Is(rest, h);
        if (wrapped && Request().Match(rest) is { Success: true } m) rest = rest[(m.Index + m.Length)..];
        rest = rest.Trim();
        return rest.Length > 0 ? new(rest, null) : new(null, OnlyAttachment);
    }

    public const string OnlyAttachment = "The user sent an attachment without a message.";

    /// <summary>A voice session hands a request over. The request is worded by a model; the words of the person are in the transcript.</summary>
    static UserText Voice(string s, bool hasTranscript)
    {
        var input = Inner(s, "input");
        bool flush = Inner(s, "source") == "transcript_tail_flush";
        string? notice = flush || string.IsNullOrEmpty(input) ? null : "Request from the voice session: " + input;
        if (hasTranscript) return new(null, notice);
        var spoken = new StringBuilder();
        bool user = false;
        foreach (var line in (Inner(s, "transcript_delta") ?? "").Split('\n'))
        {
            var l = line.Trim();
            if (Is(l, "user:")) { user = true; l = l[5..].Trim(); }
            else if (Is(l, "assistant:")) user = false;
            if (user && l.Length > 0) spoken.Append(spoken.Length > 0 ? "\n" : "").Append(l);
        }
        if (spoken.Length > 0) return new(spoken.ToString(), notice);
        return flush ? default : new(input, null);
    }

    static string? Answers(string? json)
    {
        if (string.IsNullOrEmpty(json)) return null;
        try
        {
            using var d = JsonDocument.Parse(json);
            if (d.RootElement.ValueKind != JsonValueKind.Array) return null;
            var a = d.RootElement.EnumerateArray().Select(x => x.Text("answer")).Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
            return a.Count == 0 ? null : string.Join('\n', a);
        }
        catch (JsonException) { return null; }
    }

    static bool Is(string s, string start) => s.StartsWith(start, StringComparison.Ordinal);

    static string? Inner(string s, string tag)
    {
        int a = s.IndexOf("<" + tag + ">", StringComparison.Ordinal);
        if (a < 0) return null;
        a += tag.Length + 2;
        int b = s.IndexOf("</" + tag + ">", a, StringComparison.Ordinal);
        return b < 0 ? null : s[a..b].Trim();
    }

    /// <summary>First line with text, for a title.</summary>
    public static string? FirstLine(string? text, int max = 120)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        foreach (var l in text.AsSpan().EnumerateLines())
        {
            var t = l.Trim();
            if (t.Length > 0) return t.Length <= max ? t.ToString() : string.Concat(t[..(max - 1)].TrimEnd(), "…");
        }
        return null;
    }

    /// <summary>One line with single spaces, at most <paramref name="max"/> characters.</summary>
    public static string OneLine(string text, int max)
    {
        var sb = new StringBuilder(Math.Min(text.Length, max));
        bool space = false;
        foreach (char c in text)
        {
            if (char.IsWhiteSpace(c)) { space = sb.Length > 0; continue; }
            if (space) { sb.Append(' '); space = false; }
            sb.Append(c);
            if (sb.Length >= max) { sb.Length = max - 1; return sb.Append('…').ToString(); }
        }
        return sb.ToString();
    }

    /// <summary>Removes the call of the shell around a script: "C:\...\pwsh.exe" -Command '...'.</summary>
    public static string Script(string command) => Shell().Match(command) is { Success: true } m ? m.Groups["c"].Value : command;

    /// <summary>A remote url can hold a user name and a token. Neither is stored.</summary>
    public static string? WithoutLogin(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        int s = url.IndexOf("://", StringComparison.Ordinal);
        if (s < 0) return url;
        int end = url.IndexOf('/', s + 3), at = url.LastIndexOf('@', end < 0 ? url.Length - 1 : end);
        return at > s ? url[..(s + 3)] + url[(at + 1)..] : url;
    }

    /// <summary>The same for all web addresses in a command.</summary>
    public static string WithoutLogins(string text) => text.Contains("://", StringComparison.Ordinal) ? Login().Replace(text, "") : text;

    public static string? Text(this JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    public static JsonElement Get(this JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : default;

    public static long? Number(this JsonElement e, string name) =>
        Get(e, name) is { ValueKind: JsonValueKind.Number } v && v.TryGetInt64(out long n) ? n : null;
}
