using AgentRepos.Core.Model;
using AgentRepos.Core.Tracking;

namespace AgentRepos.Core.Engine;

/// <param name="Text">Null: a name has characters that no quotation marks make safe in all shells, so there is nothing to copy.</param>
public sealed record CopyCommand(string Label, string? Text);

/// <summary>Commands that the user can copy. The app itself never changes a repository.</summary>
public static class GitCommands
{
    /// <summary>One argument in single quotes. PowerShell and bash both treat the content as plain text.</summary>
    public static string Quote(string s) => s.Length > 0 && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '-' or '_' or '.') && s[0] != '-' ? s : "'" + s.Replace("'", "''") + "'";
    static string In(string path) => "git -C " + Quote(path);

    public static string Status(string path) => In(path) + " status";
    public static string Switch(string path, string branch) => In(path) + " switch " + Quote(branch);
    public static string Push(string path, string branch) => In(path) + " push -u origin " + Quote(branch);
    public static string Diff(string path, string into, string branch) => In(path) + " diff " + Quote(into + "..." + branch);
    public static string DeleteBranch(string path, string branch) => In(path) + " branch -d " + Quote(branch);
    /// <summary>For squash and rebase merges, where "-d" refuses.</summary>
    public static string ForceDeleteBranch(string path, string branch) => In(path) + " branch -D " + Quote(branch);
    public static string RemoveWorktree(string mainPath, string path) => In(mainPath) + " worktree remove " + Quote(path);
    public static string PruneWorktrees(string mainPath) => In(mainPath) + " worktree prune -v";
    public static string BranchFromCommit(string mainPath, string name, string oid) => In(mainPath) + " branch " + Quote(name) + " " + oid;
    public static string ShowStash(string mainPath, int index) => In(mainPath) + " stash show -p " + Quote("stash@{" + index + "}");

    /// <summary>The commands that fit the state of one item, for the dialog.</summary>
    public static IReadOnlyList<CopyCommand> For(ItemDetails d)
    {
        var l = new List<CopyCommand>();
        var main = d.Repo.Snapshot.Path; var b = d.Branch; var w = d.Worktree; var local = d.Repo.Snapshot.LocalBranches.FirstOrDefault();
        if (d.Stash is { } s) { l.Add(new("Show the stash", ShowStash(main, s.Index))); return l; }
        if (d.Hidden is { } h) { l.Add(new("Make a branch from it", BranchFromCommit(main, "rescue/" + h.Oid[..8], h.Oid))); return l; }
        if (w is { Dirty: true }) l.Add(new("See the uncommitted files", Status(w.Path)));
        if (w is { Detached: true, UniqueCommits: > 0 }) l.Add(new("Keep the commits on a branch", BranchFromCommit(main, "rescue/" + w.Head[..8], w.Head)));
        if (b is { HasOpenWork: true } && local is not null)
        {
            l.Add(new("See what the branch adds", Diff(main, local, b.Name)));
            if (ItemText.OwnUnpushed(b) > 0 && d.Repo.Snapshot.RemoteUrl is not null) l.Add(new("Push the branch", Push(w is { Exists: true } ? w.Path : main, b.Name)));
        }
        if (w is { Exists: false }) l.Add(new("Remove the entries of missing folders", PruneWorktrees(main)));
        if (b is { IsMerged: true } or { Merge: MergeState.NoCommits })
        {
            if (w is { Exists: true, IsMain: false, Dirty: false }) l.Add(new("Remove the worktree", RemoveWorktree(main, w.Path)));
            if (w is not { Dirty: true } and not { IsMain: true }) l.Add(new("Delete the branch", b.Merge is MergeState.Merged or MergeState.NoCommits ? DeleteBranch(main, b.Name) : ForceDeleteBranch(main, b.Name)));
        }
        return l;
    }
}
