using AgentRepos.Core.Engine;
using AgentRepos.Core.Model;
using AgentRepos.Core.Tracking;

namespace AgentRepos.AppParts;

/// <summary>What the user wants to see in the to-do list. The address of the page has all of it, so a link and "back" always give the same list.</summary>
public sealed record TodoFilter
{
    /// <summary>The key is the value "show" of the address.</summary>
    public static readonly (string Key, string Text)[] Kinds =
    [
        ("", "All kinds"), ("uncommitted", "Uncommitted files"), ("notmerged", "Branches"), ("notpushed", "Commits that are not pushed"), ("nobranch", "Commits without a branch, stashes"),
        ("unknown", "Folders that cannot be read"), ("folders", "Folders without a repository"), ("main", "Main folders")
    ];

    public string Kind { get; init; } = "";
    public string Repo { get; init; } = "";
    /// <summary>Empty: all.</summary>
    public IReadOnlySet<string> Agents { get; init; } = new HashSet<string>();
    public string Text { get; init; } = "";
    /// <summary>Show done and snoozed items too.</summary>
    public bool Closed { get; init; }

    public bool IsOn => Kind.Length > 0 || Repo.Length > 0 || Agents.Count > 0 || Text.Length > 0;

    public static TodoFilter From(Route r) => new()
    {
        Kind = Kinds.FirstOrDefault(k => k.Key == r["show"]).Key ?? "", Repo = r["repo"] ?? "", Agents = (r["agents"] ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).ToHashSet(),
        Text = r["find"] ?? "", Closed = r["closed"] is "1"
    };

    public Route PutInto(Route r) => r.With(("show", Kind), ("repo", Repo), ("agents", string.Join(',', Agents.Order())), ("find", Text), ("closed", Closed ? "1" : null));

    public bool Fits(TodoItem t) => (Repo.Length == 0 || t.RepoName == Repo) && (Agents.Count == 0 || AgentOf(t) is { } a && Agents.Contains(a))
        && (Text.Length == 0 || t.Title.Contains(Text, StringComparison.OrdinalIgnoreCase) || t.RepoName.Contains(Text, StringComparison.OrdinalIgnoreCase) || t.Path?.Contains(Text, StringComparison.OrdinalIgnoreCase) == true)
        && Kind switch
        {
            "uncommitted" => t.Kind is TodoKind.WorktreeUncommitted or TodoKind.MainUncommitted,
            // The same branches that the overview counts, also when the first problem of the item is another one
            "notmerged" => t.Kind is TodoKind.BranchUnpushed or TodoKind.BranchNotMerged || t is { Unmerged: true, Branch: not null },
            "notpushed" => t.Kind is TodoKind.BranchUnpushed or TodoKind.LocalBranchUnpushed or TodoKind.SubmoduleUnpushed || t.Unpushed,
            "nobranch" => t.Kind is TodoKind.DetachedCommits or TodoKind.DroppedCommits or TodoKind.HiddenSnapshot or TodoKind.Stash || t.Loose,
            "unknown" => t.Kind is TodoKind.StatusUnknown or TodoKind.WorktreeUnreachable,
            "folders" => t.Kind == TodoKind.OrphanFolder, "main" => t.Kind == TodoKind.MainUncommitted, _ => true
        };

    public static string? AgentOf(TodoItem t) => t.Attribution.Creator?.Agent ?? t.Attribution.Contributors.FirstOrDefault()?.Agent;
}

/// <summary>The title of a group. A click opens or closes the group.</summary>
public sealed record TodoGroupRow(string Title, string Text, string Icon, int Count, bool AtRisk, bool IsOpen)
{
    public string Chevron => IsOpen ? "down" : "chevron";
    public string Number => Format.Number(Count);
    public bool Calm => !AtRisk;
    public override string ToString() => Title + ", " + ItemText.Count(Count, "item") + (IsOpen ? ", open. " : ", closed. ") + Text;
}
public sealed class TodoGroupLine(string key, TodoGroupRow r) : Line<TodoGroupRow>(key, r);

/// <param name="Folder">The folder that can be opened, or null.</param>
/// <param name="Inside">The row belongs to the line of folders above it.</param>
/// <param name="Busy">A mark is written now.</param>
public sealed record TodoRow(string Title, string Repo, string Why, string? Agent, ClaimLevel Level, string AgentText, string AgentTip, string When, string WhenTip, string? Folder, bool InProgress, string? DeletedAfter, TodoState State, string? Until, bool Inside, bool Busy)
{
    public bool HasRepo => Repo.Length > 0;
    public bool HasFolder => Folder is not null;
    public string FolderTip => "Open folder\n" + Folder;
    public bool CanBeDeleted => DeletedAfter is not null;
    public string DeletionText => "can be deleted after " + DeletedAfter;
    public string DeletionTip => $"The agent application can delete this folder by itself after {DeletedAfter}.";
    public bool IsOpen => State == TodoState.Open;
    public bool IsClosed => !IsOpen;
    public string StateText => State switch { TodoState.Done => "done", TodoState.Snoozed => "snoozed until " + Until, _ => "" };
    public string StateIcon => State == TodoState.Done ? "check" : "clock";
    public bool IsFree => !Busy;
    /// <summary>The first sentence says what is wrong. The next ones have times.</summary>
    public override string ToString() => Title + (HasRepo ? ", " + Repo : "") + ", " + AgentText + (InProgress ? ", in progress" : "") + (IsClosed ? ", " + StateText : "") + ". " + (Why.IndexOf(". ", StringComparison.Ordinal) is > 0 and var i ? Why[..(i + 1)] : Why);
}
public sealed class TodoLine(string key, TodoRow r) : Line<TodoRow>(key, r);

/// <summary>Many folders that no repository lists, as one line until the user opens it.</summary>
/// <param name="AgentIds">With a comma between them.</param>
/// <param name="AnyOpen">Not all of them are done or snoozed.</param>
public sealed record TodoFoldersRow(int Count, string Repo, string AgentIds, string When, bool IsOpen, bool AnyOpen, bool Busy)
{
    public string Title => Format.Number(Count) + " folders that no repository lists";
    public string Chevron => IsOpen ? "down" : "chevron";
    public bool HasRepo => Repo.Length > 0;
    public string[] Agents => AgentIds.Split(',', StringSplitOptions.RemoveEmptyEntries);
    public bool IsFree => !Busy;
    public override string ToString() => Title + (HasRepo ? ", " + Repo : "") + (IsOpen ? ", open" : ", closed");
}
public sealed class TodoFoldersLine(string key, TodoFoldersRow r) : Line<TodoFoldersRow>(key, r);

/// <param name="Items">The items behind each line, by the key of the line. A click works with the item that the user saw, also when a newer one came in the meantime.</param>
/// <param name="Repos">All repositories with items, also those that the filter hides.</param>
/// <param name="Hidden">Done and snoozed items that fit the filter.</param>
public sealed record TodoList(List<Line> Lines, Dictionary<string, List<TodoItem>> Items, List<(string Name, int Count)> Repos, List<string> Agents, int Hidden)
{
    /// <summary>An agent can leave dozens of folders of a repository that is gone. More than this become one line.</summary>
    const int MaxFolders = 3;

    public static string KeyOf(Urgency u) => "group:" + u;

    /// <param name="open">Keys of the groups and of the lines of folders that are open.</param>
    /// <param name="busy">Keys of the items whose mark is written now.</param>
    public static TodoList Of(IReadOnlyList<TodoItem> all, TodoFilter filter, IReadOnlySet<string> open, IReadOnlySet<string> busy, Coverage coverage)
    {
        var l = all.Where(t => filter.Closed || t.State == TodoState.Open).ToList();
        int hidden = all.Count(t => t.State != TodoState.Open && filter.Fits(t));

        // What the user selected stays in the lists when its last item is done. Else the filter is on and nobody sees it.
        var repos = l.CountBy(t => t.RepoName).Where(g => g.Key.Length > 0).Select(g => (Name: g.Key, Count: g.Value)).ToList();
        if (filter.Repo.Length > 0 && repos.All(r => r.Name != filter.Repo)) repos.Add((filter.Repo, 0));
        var seen = l.Select(TodoFilter.AgentOf).OfType<string>().Concat(filter.Agents).ToHashSet();

        var lines = new List<Line>();
        var items = new Dictionary<string, List<TodoItem>>();
        foreach (var g in l.Where(filter.Fits).GroupBy(t => t.Urgency).OrderBy(g => g.Key))
        {
            // A search shows its hits also in a closed group.
            bool shown = open.Contains(KeyOf(g.Key)) || filter.Text.Length > 0;
            lines.Add(new TodoGroupLine(KeyOf(g.Key), Group(g.Key, g.Count(), shown)));
            if (shown) AddRows(g.Key, [.. g], open, busy, lines, items);
        }
        if (lines.Count == 0) { var (title, text) = Empty(filter, l.Count > 0, hidden, coverage); lines.Add(new EmptyLine(title, text)); }
        return new(lines, items, [.. repos.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase)], [.. AgentIds.Trackable.Concat(seen.Order()).Distinct().Where(seen.Contains)], hidden);
    }

    static TodoGroupRow Group(Urgency u, int count, bool open) => u switch
    {
        Urgency.AtRisk => new("At risk", "Work that is only on this computer or that cannot be checked. Nobody works on it now.", "alert", count, true, open),
        Urgency.NotMerged => new("Not merged or not pushed", "Not in your local branches: it was pushed, somebody works on it now, or its folder cannot be reached. Or in a local branch that is not pushed.", "branch", count, false, open),
        _ => new("Cleanup", "Merged, empty or without a folder. Read the line below the name before you remove something.", "broom", count, false, open)
    };

    static void AddRows(Urgency u, List<TodoItem> group, IReadOnlySet<string> open, IReadOnlySet<string> busy, List<Line> lines, Dictionary<string, List<TodoItem>> items)
    {
        void Add(TodoItem t, bool inside) { lines.Add(new TodoLine(t.Key, Row(t, inside, busy.Contains(t.Key)))); items[t.Key] = [t]; }

        var many = group.Where(t => t.Kind == TodoKind.OrphanFolder).GroupBy(t => t.RepoName).Where(g => g.Count() > MaxFolders).ToDictionary(g => g.Key, g => g.ToList());
        foreach (var t in group)
        {
            if (t.Kind != TodoKind.OrphanFolder || !many.TryGetValue(t.RepoName, out var folders)) { Add(t, false); continue; }
            var key = $"folders:{u}:{t.RepoName}";
            if (!items.TryAdd(key, folders)) continue;
            lines.Add(new TodoFoldersLine(key, new(folders.Count, t.RepoName, string.Join(',', folders.Select(TodoFilter.AgentOf).OfType<string>().Distinct()), Format.Ago(folders.Max(f => f.LastActivity)), open.Contains(key), folders.Exists(f => f.State == TodoState.Open), busy.Contains(folders[0].Key))));
            if (open.Contains(key)) foreach (var f in folders) Add(f, true);
        }
    }

    static TodoRow Row(TodoItem t, bool inside, bool busy) => new(t.Title, t.RepoName, t.Why, TodoFilter.AgentOf(t), t.Attribution.Creator?.Level ?? ClaimLevel.Certain, ItemText.Creator(t.Attribution), ItemText.CreatorTooltip(t.Attribution),
        t.LastActivity is null ? "" : Format.Ago(t.LastActivity), "Last change\n" + Format.Date(t.LastActivity), t.Kind == TodoKind.CleanupMissingFolder ? null : t.Path, t.InProgress,
        t.DeletionRisk is { } d ? Format.Date(d) : null, t.State, t.State == TodoState.Snoozed ? Format.Date(t.SnoozedUntil) : null, inside, busy);

    /// <summary>"Nothing to do" is told only when everything is known.</summary>
    /// <param name="others">The filter hides items.</param>
    static (string Title, string Text) Empty(TodoFilter filter, bool others, int hidden, Coverage coverage)
    {
        var unknown = coverage.Text;
        if (filter.IsOn && others) return ("Nothing fits the filter", "Change the filter to see the other items." + (unknown is null ? "" : " " + unknown));
        var closed = hidden > 0 && !filter.Closed ? " " + ItemText.Count(hidden, "item") + (hidden == 1 ? " is" : " are") + " done or snoozed." : "";
        if (coverage.Monitored == 0) return ("Nothing is checked", unknown + " Go to Settings to change this.");
        if (unknown is not null) return ("Nothing found until now", unknown + closed);
        int off = coverage.Off;
        return ("Nothing to do", (closed.Length > 0 ? closed[1..] : "The branches on this computer are merged, and the folders are clean.") + " Branches that are only on a server are not checked."
            + (off == 0 ? "" : " " + ItemText.Count(off, "repository", "repositories") + (off == 1 ? " is" : " are") + " not monitored."));
    }
}
