using AgentRepos.Core.Model;
using AgentRepos.Core.Tracking;

namespace AgentRepos.Core.Engine;

/// <summary>
/// What the app does not know now. A sentence such as "all work is in your local branches" is allowed only when <see cref="Complete"/> is true.
/// </summary>
/// <param name="Monitored">Repositories that are monitored.</param>
/// <param name="Off">Repositories in the list that are not monitored.</param>
/// <param name="Reading">Repositories that were not read yet.</param>
/// <param name="Unreadable">Repositories whose last read failed.</param>
/// <param name="Checking">Branches whose merge test did not end yet.</param>
/// <param name="StatusUnknown">Worktrees whose status could not be read.</param>
public sealed record Coverage(int Monitored, int Off, int Reading, int Unreadable, int Checking, int StatusUnknown)
{
    public bool Complete => Monitored > 0 && Reading == 0 && Unreadable == 0 && Checking == 0 && StatusUnknown == 0;

    /// <summary>One sentence that says what is not known. Null when <see cref="Complete"/> is true.</summary>
    public string? Text
    {
        get
        {
            if (Complete) return null;
            if (Monitored == 0) return Off == 0 ? "No repository is in the list." : "No repository is monitored.";
            var parts = new List<string>();
            if (Reading > 0) parts.Add(ItemText.Count(Reading, "repository", "repositories") + (Reading == 1 ? " is" : " are") + " not read yet");
            if (Unreadable > 0) parts.Add(ItemText.Count(Unreadable, "repository", "repositories") + " cannot be read");
            if (Checking > 0) parts.Add(ItemText.Count(Checking, "branch", "branches") + (Checking == 1 ? " is" : " are") + " still checked");
            if (StatusUnknown > 0) parts.Add("the files of " + ItemText.Count(StatusUnknown, "worktree") + " cannot be read");
            var text = string.Join(", ", parts) + ".";
            return char.ToUpperInvariant(text[0]) + text[1..];
        }
    }

    public static Coverage Of(IEnumerable<RepoView> repos)
    {
        int on = 0, off = 0, reading = 0, bad = 0, checking = 0, unknown = 0;
        foreach (var r in repos)
        {
            if (!r.Config.Monitored) { off++; continue; }
            on++;
            var s = r.Snapshot;
            if (s.State == RepoState.NotScanned) reading++;
            else if (s.State != RepoState.Ok) bad++;
            checking += s.Branches.Count(b => b.Merge == MergeState.Checking);
            unknown += s.Worktrees.Count(w => w.Exists && (w.StatusError is not null || w.Work is null));
        }
        return new(on, off, reading, bad, checking, unknown);
    }
}

public sealed partial class TrackerEngine
{
    public Coverage Coverage => Coverage.Of(Repos);
}
