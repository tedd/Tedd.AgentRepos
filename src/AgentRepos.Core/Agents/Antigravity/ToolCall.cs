using System.Buffers.Text;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentRepos.Core.Agents.Antigravity;

/// <summary>The few arguments of a tool call that the index needs.</summary>
/// <param name="Short">The main argument, for the message list.</param>
/// <param name="Command">Full command line of a shell call.</param>
/// <param name="EditPath">File of a call that changes a file.</param>
sealed record ToolArgs(string? Short, string? Command, string? Cwd, string? EditPath)
{
    public static readonly ToolArgs None = new(null, null, null, null);

    // The first name that occurs gives the short text.
    static readonly byte[][] ShortNames = [.. ((string[])["CommandLine", "Path", "TargetFile", "AbsolutePath", "DirectoryPath", "Query", "query", "Pattern", "Url", "url", "focus",
        "Role", "RecordingName", "ImageName", "Action", "intention", "Message", "Prompt", "toolSummary", "toolAction"]).Select(Encoding.UTF8.GetBytes)];

    public static ToolArgs Parse(ReadOnlySpan<byte> json)
    {
        if (json.IsEmpty) return None;
        try
        {
            var r = new Utf8JsonReader(json);
            return r.Read() && r.TokenType == JsonTokenType.StartObject ? Read(ref r) : None;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { return None; }
    }

    /// <summary>Reads one object. Large values such as file contents are skipped without a copy.</summary>
    public static ToolArgs Read(ref Utf8JsonReader r)
    {
        string? text = null, command = null, cwd = null, path = null, server = null, tool = null;
        int best = int.MaxValue;
        while (r.Read() && r.TokenType == JsonTokenType.PropertyName)
        {
            int rank = Rank(ref r);
            bool isCwd = r.ValueTextEquals("Cwd"u8), isServer = r.ValueTextEquals("ServerName"u8), isTool = r.ValueTextEquals("ToolName"u8), isPath = rank is 1 or 2;
            r.Read();
            if (r.TokenType != JsonTokenType.String) { r.Skip(); continue; }
            if (rank >= best && !isCwd && !isServer && !isTool && !isPath) continue;
            var v = Unquote(r.GetString()!);
            if (v.Length == 0) continue;
            if (isCwd) { cwd = v; continue; }
            if (isServer) { server = v; continue; }
            if (isTool) { tool = v; continue; }
            if (rank == 0) command = v;
            if (isPath) path ??= v;
            if (rank < best) (best, text) = (rank, v);
        }
        return new(tool is null ? text : server is null ? tool : server + "/" + tool, command, cwd, path);
    }

    static int Rank(ref Utf8JsonReader r)
    {
        for (int i = 0; i < ShortNames.Length; i++) if (r.ValueTextEquals(ShortNames[i])) return i;
        return int.MaxValue;
    }

    /// <summary>Older transcript lines hold the values as JSON text in a JSON string.</summary>
    static string Unquote(string v)
    {
        if (v.Length < 2 || v[0] != '"' || v[^1] != '"') return v;
        try { using var d = JsonDocument.Parse(v); return d.RootElement.ValueKind == JsonValueKind.String ? d.RootElement.GetString()! : v; }
        catch (JsonException) { return v; }
    }

    /// <summary>"name: argument" in one line with at most 200 characters.</summary>
    public string Describe(string name)
    {
        if (string.IsNullOrWhiteSpace(Short)) return name;
        var sb = new StringBuilder(200).Append(name).Append(": ");
        bool space = false;
        foreach (char c in Private.Hide(Short.Length <= 400 ? Short : Short[..400]).AsSpan().Trim())
        {
            if (char.IsWhiteSpace(c)) { space = true; continue; }
            if (space) { sb.Append(' '); space = false; }
            if (sb.Length >= 199) { sb.Append('…'); break; }
            sb.Append(c);
        }
        return sb.ToString();
    }

    public static bool ChangesFile(string tool) => tool is "edit_file" or "write_file" or "replace_file_content" or "write_to_file" or "multi_replace_file_content" or "delete_file";
}

/// <summary>Command lines can hold passwords, access tokens and e-mail addresses. These must not reach the index.</summary>
static partial class Private
{
    // Not "git@host:path" and not "package@1.2.3".
    [GeneratedRegex(@"(?<![\w.+-])[\w.+-]+@(?:[\w-]+\.)+[A-Za-z]{2,}\b(?!:)")] private static partial Regex Mail();
    [GeneratedRegex(@"\b(?:gh[a-z]_|github_pat_|sk-|AIza|eyJ|xox[a-z]-|AKIA)[\w.-]{12,}|(?<=\b[Bb]earer\s+)[\w.~+/-]{12,}|(?<=://[^\s/:@]*:)[^\s/@]+(?=@)")] private static partial Regex Token();
    [GeneratedRegex(@"(?<k>(?:password|passwd|pwd|secret|api[_-]?key|token)[""']?(?:\s*[=:]\s*|\s+(?<=--[\w-]*\s+))[""']?)[^\s;""'$&|<>]{4,}", RegexOptions.IgnoreCase)] private static partial Regex Secret();

    public static string Hide(string s)
    {
        // Tokens first: "me:password@host" looks like an address.
        s = Token().Replace(s, "[hidden]");
        if (s.Contains('@')) s = Mail().Replace(s, "[e-mail]");
        return Secret().Replace(s, "${k}[hidden]");
    }
}

/// <summary>Reads facts from the output of a shell call. Works on UTF-8, so that most outputs are never decoded.</summary>
static partial class ToolOutput
{
    [GeneratedRegex(@"https://github\.com/(?<r>[\w.-]+/[\w.-]+)/pull/(?<n>\d{1,9})")] public static partial Regex PullRequestUrl();
    [GeneratedRegex(@"\bgh(?:\.exe)?[""']?\s+pr\s+create\b")] public static partial Regex PullRequestCreate();
    [GeneratedRegex(@"(?:--head|-H)[\s=]+[""']?(?<b>[^\s""']+)")] public static partial Regex PullRequestHead();
    [GeneratedRegex(@"[Rr]esets? in (?:(?<d>\d+)d)?\s*(?:(?<h>\d+)h)?\s*(?:(?<m>\d+)m)?\s*(?:(?<s>\d+)s)?")] private static partial Regex ResetsIn();

    /// <summary>True when git names a commit, a new branch or a new worktree.</summary>
    public static bool HasGitFact(ReadOnlySpan<byte> s) =>
        HasCommitLine(s) || s.IndexOf("Preparing worktree ("u8) >= 0 || s.IndexOf("Switched to a new branch '"u8) >= 0;

    /// <summary>Finds "[name 1a2b3c4] ".</summary>
    public static bool HasCommitLine(ReadOnlySpan<byte> s)
    {
        while (true)
        {
            int end = s.IndexOf("] "u8);
            if (end < 0) return false;
            int k = end;
            while (k > 0 && s[k - 1] is (>= (byte)'0' and <= (byte)'9') or (>= (byte)'a' and <= (byte)'f')) k--;
            if (end - k is >= 7 and <= 40 && k > 0 && s[k - 1] == ' ') return true;
            s = s[(end + 2)..];
        }
    }

    /// <summary>"Command exited with code 0." stands in the first lines, before the output of the command.</summary>
    public static int? ExitCode(ReadOnlySpan<byte> s)
    {
        s = s[..Math.Min(s.Length, 600)];
        var mark = "exited with code "u8;
        int i = s.IndexOf(mark);
        return i >= 0 && Utf8Parser.TryParse(s[(i + mark.Length)..], out int code, out _) ? code : null;
    }

    /// <summary>
    /// Null when the result does not tell. The exit code belongs to the last command of a line: when a build after
    /// "git worktree add" fails, the worktree exists.
    /// </summary>
    public static bool? Succeeded(string command, int? exitCode) =>
        exitCode is null ? null : exitCode == 0 ? true : command.AsSpan().Trim().IndexOfAny(";|&\n") >= 0 ? null : false;

    /// <summary>"Individual quota reached. ... Resets in 4h32m10s."</summary>
    public static bool IsQuotaReached(string error, out TimeSpan? resetsIn)
    {
        resetsIn = null;
        if (!error.Contains("quota reached", StringComparison.OrdinalIgnoreCase)) return false;
        var m = ResetsIn().Match(error);
        int N(string g) => m.Groups[g].Success && int.TryParse(m.Groups[g].ValueSpan, out var n) ? n : 0;
        var t = new TimeSpan(N("d"), N("h"), N("m"), N("s"));
        if (m.Success && t > TimeSpan.Zero) resetsIn = t;
        return true;
    }
}
