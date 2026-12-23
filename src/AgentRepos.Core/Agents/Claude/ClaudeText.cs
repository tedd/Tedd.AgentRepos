using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentRepos.Core.Model;

namespace AgentRepos.Core.Agents.Claude;

/// <summary>Decides which text a person wrote, and makes the short lines for tool calls.</summary>
static partial class ClaudeText
{
    /// <summary>Elements that Claude Code or the app put into a prompt. A person can also write about them, so only elements at the start or end are removed.</summary>
    static readonly string[] Injected = ["system-reminder", "ci-monitor-event", "side-sessions-event", "create-pr-command", "pr-created", "session-mentions", "recent-project-folders",
        "task-notification", "cross-session-message", "local-command-stdout", "local-command-stderr", "local-command-caveat"];

    /// <summary>Text of a user line that is not a tool result, a summary or marked as internal. Null when no person wrote it.</summary>
    public static (MessageRole Role, string Text)? FromUser(string text)
    {
        var t = StripInjected(text);
        if (t.Length == 0) return null;
        if (t.StartsWith("[Request interrupted by user", StringComparison.Ordinal)) return (MessageRole.Notice, "Interrupted by the user");
        if (t.StartsWith("<command-name>", StringComparison.Ordinal) || t.StartsWith("<command-message>", StringComparison.Ordinal))
        {
            var name = Element(t, "command-name")?.Trim();
            if (string.IsNullOrEmpty(name)) return null;
            if (name[0] != '/') name = "/" + name;
            // The arguments of a command are written by the person, the command alone is not worth a search hit.
            return Element(t, "command-args")?.Trim() is { Length: > 0 } args ? (MessageRole.User, name + " " + args) : (MessageRole.Notice, name);
        }
        return (MessageRole.User, t);
    }

    public static string StripInjected(string text)
    {
        var t = text.AsSpan().Trim();
        for (bool again = true; again && t.Length > 0 && (t[0] == '<' || t[^1] == '>');)
        {
            again = false;
            foreach (var tag in Injected)
            {
                if (t.Length > tag.Length + 2 && t[0] == '<' && t[1..].StartsWith(tag, StringComparison.Ordinal) && t[tag.Length + 1] is '>' or ' ' && Close(t, tag) is var end and > 0)
                { t = t[end..].TrimStart(); again = true; break; }
                if (t.Length > tag.Length + 3 && t[^1] == '>' && t[..^1].EndsWith(tag, StringComparison.Ordinal) && t[..^(tag.Length + 1)].EndsWith("</", StringComparison.Ordinal)
                    && t.LastIndexOf("<" + tag, StringComparison.Ordinal) is var start and >= 0)
                { t = t[..start].TrimEnd(); again = true; break; }
            }
        }
        return t.Length == text.Length ? text : t.ToString();
    }

    static int Close(ReadOnlySpan<char> t, string tag)
    {
        var close = "</" + tag + ">";
        int i = t.IndexOf(close, StringComparison.Ordinal);
        return i < 0 ? -1 : i + close.Length;
    }

    static string? Element(string t, string tag)
    {
        int a = t.IndexOf("<" + tag + ">", StringComparison.Ordinal);
        if (a < 0) return null;
        a += tag.Length + 2;
        int b = t.IndexOf("</" + tag + ">", a, StringComparison.Ordinal);
        return b < 0 ? null : t[a..b];
    }

    /// <summary>First line with text, at most <paramref name="max"/> characters.</summary>
    public static string? TitleFrom(string text, int max = 80)
    {
        foreach (var line in text.AsSpan().EnumerateLines())
        {
            var l = line.Trim().TrimStart("#*- ");
            if (l.Length == 0) continue;
            var s = Redact(l.Length > 1000 ? l[..1000].ToString() : l.ToString());
            return s.Length <= max ? s : Cut(s, max);
        }
        return null;
    }

    static string Cut(ReadOnlySpan<char> s, int max)
    {
        int n = max - 1;
        if (char.IsHighSurrogate(s[n - 1])) n--;
        return string.Concat(s[..n].TrimEnd(), "…");
    }

    // ---------- tool calls ----------

    /// <summary>"Bash: git status". The argument is the one that tells most, never the output or the content of a file.</summary>
    public static string ToolLine(string name, ReadOnlySpan<byte> line, Slice input)
    {
        var arg = MainArgument(name, line, input);
        if (arg is null) return name;
        var sb = new StringBuilder(name, 220).Append(": ");
        bool space = true;
        foreach (char c in arg)
        {
            if (sb.Length > 600) break;
            if (char.IsWhiteSpace(c) || char.IsControl(c)) { if (!space) sb.Append(' '); space = true; }
            else { sb.Append(c); space = false; }
        }
        var s = Redact(sb.ToString().TrimEnd().TrimEnd(':'));
        return s.Length <= 200 ? s : Cut(s, 200);
    }

    static string? MainArgument(string name, ReadOnlySpan<byte> line, Slice input)
    {
        if (input.IsEmpty) return null;
        var j = new Utf8JsonReader(input.Of(line));
        if (!j.Read() || j.TokenType != JsonTokenType.StartObject) return null;
        Slice best = default; int rank = int.MaxValue;
        while (j.Read() && j.TokenType == JsonTokenType.PropertyName)
        {
            int r = j.ValueTextEquals("file_path"u8) || j.ValueTextEquals("notebook_path"u8) || j.ValueTextEquals("command"u8) ? 0
                : j.ValueTextEquals("pattern"u8) || j.ValueTextEquals("query"u8) || j.ValueTextEquals("url"u8) || j.ValueTextEquals("skill"u8) ? 1
                : j.ValueTextEquals("description"u8) || j.ValueTextEquals("summary"u8) ? 2
                : j.ValueTextEquals("path"u8) || j.ValueTextEquals("title"u8) || j.ValueTextEquals("subject"u8) || j.ValueTextEquals("name"u8) || j.ValueTextEquals("sql"u8) ? 3
                : j.ValueTextEquals("message"u8) || j.ValueTextEquals("prompt"u8) || j.ValueTextEquals("code"u8) ? 4
                : j.ValueTextEquals("content"u8) || j.ValueTextEquals("old_string"u8) || j.ValueTextEquals("new_string"u8) ? 100 : 9;
            var v = Json.Skip(ref j, input.Start);
            if (r < rank && r < 100 && line[v.Start] == (byte)'"' && v.End - v.Start > 2) { best = v; rank = r; }
        }
        return Json.Text(line, best);
    }

    [GeneratedRegex(@"-----BEGIN [A-Z ]*PRIVATE KEY-----[\s\S]*?(?:-----END [A-Z ]*PRIVATE KEY-----|\z)|(?<k>://)[^/\s:@""']+:[^/\s@""']+(?=@)|(?<k>\b(?:Bearer|Basic)\s+)[\w.~+/=-]{8,}|\b(?:sk-|gh[pousr]_|github_pat_|xox[abprs]-|glpat-|npm_|AKIA|AIza|eyJ)[\w.-]{8,}|\b(?!git@)[\w.+-]+@[\w-]+(?:\.[\w-]+)*\.[A-Za-z]{2,}\b|(?<k>(?:password|passwd|pwd|secret|token|api[_-]?key|access[_-]?key)[""']?\s*[=:]\s*[""']?|--(?:password|token|api-key)\s+[""']?)[^\s""'&;|]{4,}",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Secret();

    /// <summary>Hides keys, passwords and e-mail addresses. They must not get into the index.</summary>
    public static string Redact(string s) => Secret().Replace(s, static m => m.Groups["k"].Value + "***");
}
