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
/// </remarks>
public static partial class SecretText
{
    const string Mark = "${k}***";

    [GeneratedRegex(@"-----BEGIN [A-Z ]*PRIVATE KEY-----[\s\S]*?(?:-----END [A-Z ]*PRIVATE KEY-----|\z)")] private static partial Regex KeyBlock();
    [GeneratedRegex(@"\b(?:sk-[\w.-]{16,}|npm_[A-Za-z0-9]{16,}|(?:gh[pousr]_|github_pat_|xox[abprs]-|glpat-|AKIA|AIza|eyJ)[\w.-]{8,})")] private static partial Regex Token();

    // "Bearer" and "Basic" are also normal words. Without "Authorization", the next word must have a digit.
    [GeneratedRegex(@"(?<k>\bAuthorization[""'\\]*[ \t]*[:=][ \t]*[""'\\]*(?:Bearer|Basic|token)[ \t]+)[^\s""'\\]{4,}|(?<k>\b(?:Bearer|Basic)[ \t]+)(?=[\w.~+/=-]*\d)[\w.~+/=-]{8,}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Header();

    // password=x, "api_key": "x", TOKEN: x, --token x. Not the type or the empty value in a line of code.
    [GeneratedRegex(@"(?<k>(?:password|passwd|pwd|secret|token|(?:api|access|account)[_-]?key)(?:(?:\\?[""'])?[ \t]*[=:][ \t]*|[ \t](?<=--[\w-]{0,40}[ \t])[ \t]*)(?:\\?[""'])?)(?!(?:string|null|none|true|false|undefined|CancellationToken)\b)[^\s""'&;|]{4,}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Value();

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
        text = Value().Replace(Header().Replace(Token().Replace(text, "***"), Mark), Mark);
        return at ? Mail().Replace(text, "***") : text;
    }

    /// <summary>For a title that the reader cuts itself: a part that is long enough for every title, without secrets.</summary>
    public static string Hide(ReadOnlySpan<char> line) => Hide((line.Length > 1000 ? line[..1000] : line).ToString());
}
