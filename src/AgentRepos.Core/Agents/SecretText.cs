using System.Text.RegularExpressions;

namespace AgentRepos.Core.Agents;

/// <summary>
/// Hides keys, tokens, passwords and e-mail addresses. The index is a second copy of the chats, and these must not get into it.
/// The index store calls it for each message, title and git command of all agents. A reader calls it only for a title:
/// before the title is cut, because half a password does not look like one, and before the title goes into a cursor.
/// </summary>
/// <remarks>
/// Each expression starts with fixed words, so that a text without them costs nearly nothing. The two that do not are used only
/// for a text with "@". No expression can start again at each character of a long line.
/// A value that starts with a quote goes to the closing quote in the same line, else it is one word.
/// </remarks>
public static partial class SecretText
{
    const string Mark = "${k}***";

    [GeneratedRegex(@"-----BEGIN [A-Z ]*PRIVATE KEY-----[\s\S]*?(?:-----END [A-Z ]*PRIVATE KEY-----|\z)")] private static partial Regex KeyBlock();
    [GeneratedRegex(@"\b(?:sk-[\w.-]{16,}|npm_[A-Za-z0-9]{16,}|(?:gh[pousr]_|github_pat_|xox[abprs]-|glpat-|AKIA|AIza|eyJ)[\w.-]{8,})")] private static partial Regex Token();

    // "Bearer" and "Basic" are also normal words. Without "Authorization", the next word must have a digit.
    [GeneratedRegex(@"(?<k>\bAuthorization[""'\\]*[ \t]*[:=][ \t]*[""'\\]*(?:Bearer|Basic|token)[ \t]+)[^\s""'\\]{4,}|(?<k>\b(?:Bearer|Basic)[ \t]+)(?=[\w.~+/=-]*\d)[\w.~+/=-]{8,}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Header();

    // One word that is alone on the next line. Not a name with its own value, a call or a statement below "if token:", or the start of a code block.
    const string NextLine = @"(?:\r?\n[ \t]*(?=(?!```|(?:return|pass|break|continue|raise);?(?:\s|\z))(?>[^\s(<]+)(?<!:)[ \t]*(?:\r?\n|\z)))?";
    // The type or the empty value in a line of code. The word must end there: a password can start with "true-", and a phrase in quotes with "none ".
    const string NoValue = @"(?!CancellationToken\b|string\.|(?:string|null|none|true|false|undefined)[?!.]?(?:\z|[""',;&|()<>{}\[\]\\]|(?<![""']\w+[?!.]?)\s))";

    // password=x, "api_key": "x", TOKEN: x, --token x
    [GeneratedRegex(@"(?<k>(?:password|passwd|pwd|secret|token|(?:api|access|account)[_-]?key)(?:(?:\\?[""'])?[ \t]*[=:][ \t]*" + NextLine + @"|[ \t](?<=--[\w-]{0,40}[ \t])[ \t]*)(?:\\?[""'])?)" + NoValue
        + @"(?:(?<="")(?=\S)(?>[^""\r\n]{4,})(?="")|(?<=')(?=\S)(?>[^'\r\n]{4,})(?=')|[^\s""'&;|]{4,})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Value();

    // The words between a command and an option. A line can continue after \ (bash), ` (PowerShell) or ^ (cmd).
    const string Continued = @"[ \t]+(?:[\\`^]\r?\n[ \t]*)?";
    const string Words = "(?:" + Continued + @"(?!&&)(?>[^\s|;]+)){0,40}?" + Continued;

    // Commands that take a password without its name. In most other commands "-p" is a port or a path, and "-u" is not a login.
    [GeneratedRegex(@"(?<k>\bcurl(?:\.exe)?" + Words + @"-(?:[A-Za-z]{0,8}u|-user)[ \t=]*[""']?(?!\d+:\d)[^\s:""']{1,200}:"
        + @"|\b(?:docker|podman)[ \t]+login" + Words + @"-p[ \t=]*[""']?(?!\d+:\d)"
        + @"|\b(?:mysql|mariadb)[\w-]{0,8}(?:\.exe)?" + Words + @"(?-i:-p)[""']?(?!\d+:\d|(?:ath|rint|rune)\b)"
        + @"|\bsshpass[ \t]+(?-i:-p)[ \t]*[""']?|\bConvertTo-SecureString(?:[ \t]+-[A-Za-z]+){0,4}[ \t]+[""'])"
        + @"(?:(?<=""(?:[^\s:""']+:)?)[^""\r\n]+|(?<='(?:[^\s:""']+:)?)[^'\r\n]+|[^\s""'&;|]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Command();

    // https://name:password@host and https://token@host
    [GeneratedRegex(@"(?<k>://)(?!git@)[^/\s:@""'?#]+(?::[^/\s@""']*)?(?=@)")] private static partial Regex Login();

    // Not git@host:path, package@1.2.3 or icon@2x.png.
    [GeneratedRegex(@"(?<![\w.+-])(?!git@)[\w.+-]+@(?!\d+\.\d|\dx\.)[\w-]+(?:\.[\w-]+)*\.[A-Za-z]{2,}\b")] private static partial Regex Mail();

    /// <summary>Gives the same instance when there is nothing to hide.</summary>
    public static string Hide(string text)
    {
        text = KeyBlock().Replace(text, "***");
        bool at = text.Contains('@');
        if (at) text = Login().Replace(text, Mark);
        text = Value().Replace(Header().Replace(Command().Replace(Token().Replace(text, "***"), Mark), Mark), Mark);
        return at ? Mail().Replace(text, "***") : text;
    }

    /// <summary>For a title that the reader cuts itself: a part that is long enough for every title, without secrets.</summary>
    public static string Hide(ReadOnlySpan<char> line) => Hide((line.Length > 1000 ? line[..1000] : line).ToString());
}
