using AgentRepos.Core.Model;

namespace AgentRepos.AppParts;

/// <summary>The text of the field "Local branches": names with commas between them.</summary>
static class BranchNames
{
    const int MaxOffered = 60;
    static readonly char[] Between = [',', ' ', ';'];

    public static IReadOnlyList<string> Parse(string? text) => [.. (text ?? "").Split(Between, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct()];
    public static string ToText(IEnumerable<string> names) => string.Join(", ", names);

    /// <summary>All names, the probable ones first: names without a folder, then the newest work.</summary>
    public static IReadOnlyList<string> Of(RepoSnapshot? s) => s is not { State: RepoState.Ok } ? []
        : [.. s.Branches.OrderBy(b => b.Name.Count(c => c == '/')).ThenByDescending(b => b.TipDate).Select(b => b.Name)];

    /// <summary>The names to choose from. A name that is in the text already is not one of them.</summary>
    /// <param name="writing">The user writes the last name now, so only names with these letters fit.</param>
    public static IReadOnlyList<string> Offer(string text, IReadOnlyList<string> all, bool writing)
    {
        var (before, word) = Split(text, writing);
        return [.. all.Except(before).Where(n => n.Contains(word, StringComparison.OrdinalIgnoreCase) && n != word)
            .OrderByDescending(n => n.StartsWith(word, StringComparison.OrdinalIgnoreCase)).Take(MaxOffered)];
    }

    /// <summary>The text after the user chose a name. It takes the place of the name that the user writes, or it comes after the others.</summary>
    public static string Choose(string text, string name, bool writing) => ToText(Split(text, writing).Before.Append(name));

    static (IReadOnlyList<string> Before, string Word) Split(string text, bool writing)
    {
        int at = writing ? text.LastIndexOfAny(Between) + 1 : text.Length;
        return (Parse(text[..at]), text[at..]);
    }
}
