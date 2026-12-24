using System.Globalization;
using System.Text;
using AgentRepos.Core.Model;
using AgentRepos.Core.Tracking;

namespace AgentRepos.Core.Engine;

/// <param name="Text">Null: there is nothing to copy, and <paramref name="Reason"/> says why.</param>
public sealed record CopyCommand(string Label, string? Text, string? Reason = null);

/// <summary>
/// Commands that the user can copy. The app itself never changes a repository. The names of branches and folders come from other people,
/// and the user can paste into PowerShell, cmd or bash. Thus each method gives null when a name is not safe in all of them.
/// </summary>
public static class GitCommands
{
    /// <summary>One argument in single quotes for PowerShell, which also ends a text at a typographic quotation mark (U+2018 to U+201B).</summary>
    public static string Quote(string s)
    {
        if (s.Length > 0 && s[0] != '-' && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '-' or '_' or '.')) return s;
        var t = new StringBuilder("'");
        foreach (char c in s) { t.Append(c); if (c is (char)39 or >= (char)0x2018 and <= (char)0x201B) t.Append(c); }
        return t.Append("'").ToString();
    }

    /// <summary>
    /// True for letters of all languages, digits and marks that no shell changes inside single quotation marks. cmd does not know these
    /// quotation marks at all, thus "&amp;", "|", "^", "%" and the like are out, and so are characters that nobody can see.
    /// </summary>
    public static bool IsSafe(string s)
    {
        foreach (var r in s.EnumerateRunes())
            if (!Rune.IsLetterOrDigit(r) && Rune.GetUnicodeCategory(r) is not (UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark) && !(r.IsAscii && " /\\-_.:#@+=,()[]{}~".Contains((char)r.Value))) return false;
        return s.Length > 0;
    }

    static string? Git(string path, string command, params ReadOnlySpan<string> names)
    {
        if (!IsSafe(path)) return null;
        // A backslash before the last quotation mark would be a part of the name.
        var t = new StringBuilder("git -C ").Append(Quote(Path.TrimEndingDirectorySeparator(path))).Append(' ').Append(command);
        foreach (var n in names)
        {
            if (!IsSafe(n)) return null;
            t.Append(n[0] == '-' ? " -- " : " ").Append(Quote(n));
        }
        return t.ToString();
    }

    const string Heads = "refs/heads/";
    static bool IsOid(string s) => s.Length >= 8 && s.All(char.IsAsciiHexDigit);

    public static string? Status(string path) => Git(path, "status");
    /// <summary>For a submodule, whose commits are often on no branch.</summary>
    public static string? UnpushedCommits(string path) => Git(path, "log HEAD --branches --not --remotes");
    public static string? Switch(string path, string branch) => Git(path, "switch", branch);
    /// <summary>The full reference, because git reads a name that starts with "+" as "overwrite".</summary>
    public static string? Push(string path, string branch) => Git(path, "push -u origin", Heads + branch);
    /// <param name="into">Full reference, for example refs/heads/main. A tag can have the same short name.</param>
    public static string? Diff(string path, string into, string branch) => Git(path, "diff", into + "..." + Heads + branch);
    public static string? DeleteBranch(string path, string branch) => Git(path, "branch -d", branch);
    /// <summary>
    /// For squash and rebase merges, where "-d" refuses. "-D" would delete each later commit too. This command fails when the branch is not at the
    /// tested commit any more. It does not look if a worktree has the branch.
    /// </summary>
    /// <param name="tip">The tested commit.</param>
    public static string? ForceDeleteBranch(string path, string branch, string tip) => IsOid(tip) ? Git(path, "update-ref --no-deref -d", Heads + branch, tip) : null;
    public static string? RemoveWorktree(string mainPath, string path) => Git(mainPath, "worktree remove", path);
    public static string? PruneWorktrees(string mainPath) => Git(mainPath, "worktree prune -v");
    /// <summary>Writes the .git file of a worktree again. The index is in the repository, so git then shows the files as before.</summary>
    public static string? RepairWorktrees(string mainPath) => Git(mainPath, "worktree repair");
    public static string? BranchFromCommit(string mainPath, string name, string oid) => Git(mainPath, "branch", name, oid);
    /// <summary>For a folder of another Windows account, which git refuses to read. It changes only the settings of the user.</summary>
    public static string? Trust(string path) => IsSafe(path) ? "git config --global --add safe.directory " + Quote(Path.TrimEndingDirectorySeparator(path).Replace('\\', '/')) : null;
    public static string? ShowStash(string mainPath, int index) => Git(mainPath, "stash show -p", "stash@{" + index.ToString(CultureInfo.InvariantCulture) + "}");

    /// <summary>
    /// The commands that fit the state of one item, for the dialog. An entry without a text stays in the list, so that the window can say why.
    /// A command that deletes something is in the list only when the app knows that no work goes with it. It has a text only when the app knows this now.
    /// </summary>
    public static IReadOnlyList<CopyCommand> For(ItemDetails d)
    {
        var l = new List<CopyCommand>();
        var repo = d.Repo.Snapshot; var main = repo.Path; var b = d.Branch; var w = d.Worktree;
        void Add(string label, string? text) => l.Add(new(label, text, text is null ? "A name has characters that are not safe in all shells." : null));
        void Keep(string label, string oid) { if (IsOid(oid)) Add(label, BranchFromCommit(main, "rescue/" + oid[..8], oid)); }

        if (d.Stash is { } s) { Add("Show the stash", ShowStash(main, s.Index)); return l; }
        if (d.Hidden is { } h) { Keep("Make a branch from it", h.Oid); return l; }

        if (w is { Exists: true, Dirty: true }) Add("See the uncommitted files", Status(w.Path));
        else if (w is { Exists: true, StatusError: not null }) Add("See the status of the folder", Status(w.Path));
        if (w is { Exists: true }) foreach (var m in w.ModuleWork.Where(m => m.Commits > 0)) Add("See the commits in " + m.Path, UnpushedCommits(Path.Combine(w.Path, m.Path.Replace('/', '\\'))));
        if (w is { Missing: WorktreeMissing.NoGitFile }) Add("Write the missing .git file of the folder again", RepairWorktrees(main));
        // The commits are in the repository, so this works also when the folder is gone.
        if (w is { Branch: null, UniqueCommits: > 0 }) Keep("Keep the commits on a branch", w.Head);
        // One branch for each row of lost commits, because the first one does not lead to the others
        foreach (var lost in new[] { b?.DroppedTip, w?.DroppedTip }.OfType<string>().Concat(b?.OtherDroppedTips ?? []).Concat(w?.OtherDroppedTips ?? []).Distinct()) Keep("Keep the removed commits on a branch", lost);

        if (b is { HasOpenWork: true } && (b.ComparedWith ?? repo.LocalBranches.FirstOrDefault()) is { } local)
            Add("See what the branch adds", Diff(main, (repo.Branches.Any(x => x.Name == local) ? Heads : "refs/remotes/origin/") + local, b.Name));
        if (b is { HasOpenWork: true } or { IsLocalBranch: true } && ItemText.OwnUnpushed(b) > 0 && repo.RemoteUrl is not null) Add("Push the branch", Push(w is { Exists: true } ? w.Path : main, b.Name));

        // "prune" acts on all missing worktrees at once. With the entry of a worktree its reflog goes, and that can be the last trace of commits.
        bool prune = w is { Exists: false } && repo.Worktrees.All(x => x.Exists || x is { Missing: WorktreeMissing.Deleted, UniqueCommits: 0, DroppedTip: null });
        // git itself refuses when there are submodules. A command with "--force" would also delete files that are newer than the last scan.
        bool remove = w is { IsMain: false, KnownClean: true, Operation: GitOperation.None, HasSubmodules: false, DroppedTip: null } && (w.Branch is not null || w.UniqueCommits == 0);
        bool done = b is null ? w is { Branch: null } : b.DroppedTip is null && (b.IsMerged || b.Merge == MergeState.NoCommits);

        string? old = !d.Repo.Config.Monitored ? "AgentRepos does not monitor this repository, so newer work is not known. Switch the monitoring on to get this command."
            : repo.State != RepoState.Ok ? "AgentRepos cannot read this repository now, so newer work is not known."
            : d.Reading ? "AgentRepos reads this repository now. This command is here when that is done." : null;
        void Delete(string label, string? text) { if (old is null) Add(label, text); else l.Add(new(label, null, old)); }

        if (prune) Delete("Remove the entries of missing folders", PruneWorktrees(main));
        if (done && remove)
            Delete("Remove the worktree" + (w!.Work!.IgnoredTotal is > 0 and var n ? " and " + ItemText.Count(n, "ignored file or folder", "ignored files or folders") : ""), RemoveWorktree(main, w.Path));
        if (!done || b is null || !(w is null || remove || prune)) return l;
        if (b.Merge is not (MergeState.MergedByRebase or MergeState.MergedBySquash or MergeState.MergedEarlier)) Delete("Delete the branch", DeleteBranch(main, b.Name));
        else if (w is null || old is not null) Delete("Delete the branch", ForceDeleteBranch(main, b.Name, b.Tip));
        // "branch -d" refuses as long as a worktree has the branch. The other command does not, and the folder would lose its HEAD.
        else l.Add(new("Delete the branch", null, w.Exists ? "Remove the worktree first." : "Remove the entries of missing folders first."));
        return l;
    }
}
