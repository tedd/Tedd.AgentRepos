using AgentRepos.Core.Model;
using AgentRepos.Core.Tracking;

namespace AgentRepos.AppParts;

/// <summary>One repository in the list of Settings.</summary>
/// <param name="Problem">Why it cannot be read.</param>
/// <param name="Hint">The app took a branch that the user must confirm.</param>
/// <param name="Wrong">Names in the setting that are no branches.</param>
/// <param name="NotMerged">Number of branches with work outside the local branches, or why it is not known.</param>
public sealed record RepoSetRow(string Id, string Name, string Path, bool Monitored, string Branches, string Placeholder, string? Problem, string? ProblemTip, string? Hint, string? Wrong, string NotMerged, string? NotMergedTip, bool HasWork)
{
    public bool HasProblem => Problem is not null;
    public bool HasHint => Hint is not null;
    public bool HasWrong => Wrong is not null;
    public bool NoWork => !HasWork;
    public string MonitorName => "Monitor " + Name;
    public string BranchesName => "Local branches of " + Name;
    public string RemoveName => "Remove " + Name + " from the list";
    public string OpenName => NotMerged + " not merged in " + Name;
    public override string ToString() => Name + (Monitored ? "" : ", not monitored") + (Problem is null ? "" : ", " + Problem);

    /// <param name="s">Null, or not read, for a repository that is not monitored.</param>
    public static RepoSetRow Of(RepoConfig r, RepoSnapshot? s)
    {
        bool ok = s is { State: RepoState.Ok }, own = r.LocalBranches.Count > 0;
        var problem = !r.Monitored || s is null or { State: RepoState.Ok or RepoState.NotScanned } ? null
            : s.State switch { RepoState.Missing => "The folder does not exist now", RepoState.DubiousOwnership => "Another Windows account owns the folder", _ => "It cannot be read" };
        var hint = ok && !own && s is { LocalBranchGuessed: true, LocalBranches: [var guess, ..] } ? Format.Guessed(guess) : null;
        // The snapshot is older than the setting for a moment, so a branch that exists is never called wrong.
        var wrong = ok ? r.LocalBranches.Where(b => !s!.LocalBranches.Contains(b) && !s.Branches.Any(x => x.Name == b)).ToList() : [];
        var (count, tip) = NotMergedIn(r, s);
        return new(r.Id, r.DisplayName, r.Path, r.Monitored, BranchNames.ToText(r.LocalBranches), "automatic: " + (!own && s is { LocalBranches: [var first, ..] } ? first : "main"),
            problem, problem is null ? null : s!.Error, hint, wrong.Count == 0 ? null : "No branch with the name " + BranchNames.ToText(wrong), count, tip, tip is not null);
    }

    static (string Count, string? Tip) NotMergedIn(RepoConfig r, RepoSnapshot? s)
    {
        if (!r.Monitored) return ("not read", null);
        if (s is null or { State: RepoState.NotScanned }) return ("reading", null);
        if (!Format.HasData(s)) return ("unknown", null);
        int open = s.Branches.Count(b => b.HasOpenWork), checking = s.Branches.Count(b => b.Merge == MergeState.Checking);
        return (open.ToString(), open == 0 ? null : ItemText.Count(open, "branch has", "branches have") + " work that is not in " + BranchNames.ToText(s.LocalBranches)
            + (checking == 0 ? "" : "\nThe app still checks " + ItemText.Count(checking, "branch", "branches")) + (s.State == RepoState.Ok ? "" : "\nThe last read failed. This is the state from before.") + "\nClick to open the repository");
    }
}
