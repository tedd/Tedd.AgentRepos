using AgentRepos.Core.Model;
using AgentRepos.Core.Tracking;

namespace AgentRepos.Core.Engine;

/// <summary>
/// What the app does not know now. A sentence such as "all work is in your local branches" is allowed only when <see cref="Complete"/> is true.
/// </summary>
/// <param name="Monitored">Repositories that are monitored.</param>
/// <param name="Off">Repositories in the list that are not monitored.</param>
/// <param name="Reading">Repositories that were not read yet, or whose data from the last run of the app is still compared.</param>
/// <param name="Unreadable">Repositories whose last read failed.</param>
/// <param name="Checking">Branches whose merge test did not end yet.</param>
/// <param name="StatusUnknown">Worktrees whose uncommitted files are not known: the read failed, or the folder cannot be reached now.</param>
/// <param name="Guessed">Repositories whose local branch is a guess, so "merged" can be wrong there.</param>
public sealed record Coverage(int Monitored, int Off, int Reading, int Unreadable, int Checking, int StatusUnknown, int Guessed = 0)
{
    public bool Complete => Monitored > 0 && Reading == 0 && Unreadable == 0 && Checking == 0 && StatusUnknown == 0 && Guessed == 0;

    /// <summary>One sentence that says what is not known. Null when <see cref="Complete"/> is true.</summary>
    public string? Text
    {
        get
        {
            if (Complete) return null;
            if (Monitored == 0) return Off == 0 ? "No repository is in the list." : "No repository is monitored.";
            var parts = new List<string>();
            if (Reading > 0) parts.Add(ItemText.Count(Reading, "repository is", "repositories are") + " not read yet");
            if (Unreadable > 0) parts.Add(ItemText.Count(Unreadable, "repository", "repositories") + " cannot be read");
            if (Checking > 0) parts.Add("the app still checks if " + ItemText.Count(Checking, "branch is", "branches are") + " merged");
            if (StatusUnknown > 0) parts.Add("it is not known if " + ItemText.Count(StatusUnknown, "worktree has", "worktrees have") + " uncommitted files");
            if (Guessed > 0) parts.Add("the local branch of " + ItemText.Count(Guessed, "repository", "repositories") + " is a guess");
            var text = ItemText.Join(parts) + ".";
            return char.ToUpperInvariant(text[0]) + text[1..];
        }
    }

    /// <param name="isOld">Tells which data is still from the last run of the app.</param>
    public static Coverage Of(IEnumerable<RepoView> repos, Func<RepoView, bool>? isOld = null)
    {
        int on = 0, off = 0, reading = 0, bad = 0, checking = 0, unknown = 0, guessed = 0;
        foreach (var r in repos)
        {
            if (!r.Config.Monitored) { off++; continue; }
            on++;
            var s = r.Snapshot;
            if (s.State is not (RepoState.Ok or RepoState.NotScanned)) { bad++; continue; }
            if (s.State == RepoState.NotScanned || isOld?.Invoke(r) == true) { reading++; continue; }
            if (s.LocalBranchGuessed) guessed++;
            checking += s.Branches.Count(b => b.Merge == MergeState.Checking);
            unknown += s.Worktrees.Count(w => w.Exists ? w.StatusError is not null || w.Work is null : w.Missing is not (WorktreeMissing.None or WorktreeMissing.Deleted));
        }
        return new(on, off, reading, bad, checking, unknown, guessed);
    }
}

public sealed partial class TrackerEngine
{
    public Coverage Coverage => CoverageOf(Settings.Current.Repos.Select(r => _repos.GetValueOrDefault(r.Id)?.View).OfType<RepoView>());
    public Coverage CoverageOf(IEnumerable<RepoView> repos) => Coverage.Of(repos, r => _repos.GetValueOrDefault(r.Config.Id) is { CatchUp: true });
}
