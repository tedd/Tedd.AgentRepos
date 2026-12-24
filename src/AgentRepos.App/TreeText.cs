using AgentRepos.Core.Engine;
using AgentRepos.Core.Model;
using AgentRepos.Core.Tracking;

namespace AgentRepos.AppParts;

/// <summary>The words and pictures of a line in the tree of a repository.</summary>
public static class TreeText
{
    /// <summary>The branches and the folder of the user. No agent is searched for them.</summary>
    public static bool Own(TreeNode n) => n.Branch is { IsLocalBranch: true } || n.Branch is null && n.Worktree is { IsMain: true };

    public static string? Agent(TreeNode n) => n.Attribution.Creator?.Agent ?? (n.Worktree is null ? null : n.Attribution.Contributors.FirstOrDefault()?.Agent);

    /// <summary>Null for a branch of an agent: its picture is the agent.</summary>
    public static (string? Icon, string? Tip) Picture(TreeNode n) =>
        Own(n) ? n.Branch is null ? ("repo", "The main folder of the repository") : ("branch", "Your local branch\nAll other work is compared with it.")
        : n.Worktree is not null ? ("worktree", "Worktree: a second folder of the same repository")
        : n.Stash is not null ? ("stash", "Stash") : n.Hidden is not null ? ("ghost", "Hidden snapshot of Codex") : (null, null);

    /// <param name="titles">Worktree id to its short name.</param>
    public static string Title(TreeNode n, IReadOnlyDictionary<string, string> titles) =>
        n.Branch?.Name ?? (n.Worktree is { } w ? w.IsMain ? "Main folder" : titles.GetValueOrDefault(w.Id, w.Id) : n.Stash is { } s ? s.Message : n.Hidden!.Subject);

    /// <summary>The line below the title.</summary>
    public static string Second(TreeNode n)
    {
        if (n.Branch is { } b)
            return b.IsLocalBranch ? "Your local branch" + (b.TipDate is null ? "" : ", last commit " + Format.Ago(b.TipDate))
                : (b.CreatedAt is null ? "Creation date not known" : "Created " + Format.Date(b.CreatedAt)) + (b.TipSubject.Length > 0 ? " · " + b.TipSubject : "");
        if (n.Worktree is { } w) return (w.IsMain || w.CreatedAt is null ? "" : "Created " + Format.Date(w.CreatedAt) + " · ") + w.Path;
        return n.Stash is { } s ? "Stashed " + Format.Date(s.At) + (s.Branch is null ? "" : " on " + s.Branch)
            : "Saved " + Format.Date(n.Hidden!.At) + " · " + ItemText.Count(n.Hidden.UniqueCommits, "commit") + " that no branch has";
    }

    // ---------- badges ----------

    /// <summary>The badges after the title.</summary>
    public static List<Mark> Marks(TreeNode n, RepoSnapshot s)
    {
        var l = new List<Mark>();
        if (n.Branch is { } b)
        {
            if (b.IsMerged) l.Add(new(b.Merge switch { MergeState.MergedBySquash => "merged by squash", MergeState.MergedByRebase => "merged by rebase", MergeState.MergedEarlier => "merged earlier", _ => "merged" },
                "merge", BadgeKind.Good, ItemText.BranchState(b, s.LocalBranches.FirstOrDefault())));
            else if (b.Merge == MergeState.NoCommits) l.Add(new("empty", Tip: "No commits of its own"));
            if (b.DroppedTip is not null) l.Add(Dropped(b.DroppedCommits));
            if (b is { HasOpenWork: true, Conflicts: true }) l.Add(new("conflicts", "warning", BadgeKind.Warning, "A merge into the local branch gives conflicts now."));
        }
        else if (n.Worktree is { } w)
        {
            if (!w.Exists) l.Add(new(Format.Missing(w).Badge, "warning", BadgeKind.Warning, Format.Missing(w).Text));
            if (w.Detached) l.Add(new("no branch", Tip: "No branch is checked out here"));
            else if (w.Exists && s.Branches.All(x => x.Name != w.Branch)) l.Add(new("no commit yet", Tip: $"The branch {w.Branch} has no commit yet."));
            if (w.DroppedTip is not null) l.Add(Dropped(w.DroppedCommits, "left behind"));
            if (w.ModuleWork.Count > 0) l.Add(new("submodule not pushed", "push", BadgeKind.Critical, string.Join("\n", w.ModuleWork.Select(Format.Module))));
            if (w.Operation != GitOperation.None) l.Add(new(ItemText.Operation(w.Operation).ToLowerInvariant(), "warning", BadgeKind.Warning));
            if (w.Locked) l.Add(new("locked", Tip: w.LockReason));
        }
        return l;
    }

    static Mark Dropped(int n, string how = "removed by a reset or rebase") => new(ItemText.Count(Math.Max(1, n), "commit") + " " + how.Split(' ')[0], "commit", BadgeKind.Critical,
        Format.DroppedTitle(n, how) + "\n" + Format.Dropped(n) + " Open the details for the command that brings " + (n < 2 ? "it" : "them") + " back.");

    /// <summary>The uncommitted files of a worktree. A closed branch shows those of its folder, so that the work is visible all the same.</summary>
    /// <param name="words">False: only the number or the picture. The words are in the tooltip.</param>
    public static Mark Files(TreeNode n, bool? open, bool words)
    {
        var tree = n.Worktree ?? (open == false ? n.Children.FirstOrDefault(c => c.Worktree is not null)?.Worktree : null);
        return tree switch
        {
            null => Mark.None,
            // The row of the worktree has the reason after its title.
            { Exists: false } => n.Worktree is not null ? Mark.None : Fit(new("folder", "warning", BadgeKind.Warning, Format.Files(tree)), words),
            { Dirty: true, Work: { } w } => Number(w.Total, "file", tree.StatusError is null ? "file" : "warning", BadgeKind.Warning, tree.StatusError is null ? w.Remark : Format.Files(tree), words),
            { StatusError: not null } => Fit(new("unknown", "warning", BadgeKind.Warning, Format.Files(tree)), words),
            { KnownClean: true } => new("clean", Kind: BadgeKind.Plain, Tip: tree.Work!.Remark),
            _ => new("not read", Kind: BadgeKind.Plain, Tip: "The files were not read yet.")
        };
    }

    /// <summary>The commits that are not in the local branches.</summary>
    public static Mark Commits(TreeNode n, bool words) => n switch
    {
        { Branch: { Merge: MergeState.Checking } } => Fit(new("checking", "clock", BadgeKind.Plain, "AgentRepos looks for squash and rebase merges."), words),
        { Branch: { HasOpenWork: true, Ahead: > 0 } b } => Number(b.Ahead, "commit", null, BadgeKind.Strong, null, words),
        { Worktree: { UniqueCommits: > 0 } w } => Number(w.UniqueCommits, "commit", "commit", BadgeKind.Critical, "These commits are on no branch. Git deletes them some time after the worktree is removed.", words),
        _ => Mark.None
    };

    public static Mark Pushed(TreeNode n, bool words) => n.Branch switch
    {
        { HasOpenWork: true, Unpushed: > 0 } b => Number(ItemText.OwnUnpushed(b), "commit", "push", BadgeKind.Critical, ItemText.Count(ItemText.OwnUnpushed(b), "commit") + " only on this computer", words, repeat: false),
        { IsLocalBranch: true, Unpushed: > 0 } b => Number(b.Unpushed, "commit", "push", BadgeKind.Warning, ItemText.Count(b.Unpushed, "commit") + " of your local branch, not pushed", words, repeat: false),
        { HasOpenWork: true } b => new("pushed", Kind: BadgeKind.Plain, Tip: "Pushed\n" + Format.RemoteCopy(b)),
        _ => Mark.None
    };

    /// <summary>The three marks above for a small window, where they stand in the second line. There no column title says what a number is.</summary>
    public static List<Mark> Below(TreeNode n, bool? open)
    {
        var (files, commits) = (Files(n, open, false), Commits(n, false));
        if (IsNumber(files)) files = files with { Tip = "Uncommitted: " + files.Tip };
        if (IsNumber(commits)) commits = commits with { Icon = commits.Icon ?? "branch", Tip = "Not merged: " + commits.Tip };
        return [.. new[] { files, commits, Pushed(n, false) }.Where(m => m != Mark.None)];
    }

    static bool IsNumber(Mark m) => m.Text.Length > 0 && char.IsAsciiDigit(m.Text[0]);

    static Mark Fit(Mark m, bool words) => words ? m : m.Short();

    /// <param name="repeat">False when the tooltip has the full number already.</param>
    static Mark Number(int n, string unit, string? icon, BadgeKind kind, string? tip, bool words, bool repeat = true)
    {
        var m = new Mark(ItemText.Count(n, unit), icon, kind, tip);
        // The columns have room for four digits.
        var number = n < 10_000 ? Format.Number(n) : Format.Short(n);
        if (words && n < 10_000) return m;
        var text = words ? number + " " + unit + "s" : number;
        return repeat ? m.Short(text) : m with { Text = text };
    }

    /// <summary>The whole line in words, for a screen reader.</summary>
    public static string Name(TreeNode n, string title, IEnumerable<Mark> marks, bool? open)
    {
        // A number needs the title of its column. The words "clean" and "pushed" do not.
        static string With(Mark m, string column) => IsNumber(m) ? m.Text + " " + column : m.Text;
        List<string?> l = [title, Own(n) ? null : n.Worktree is not null ? "worktree" : Picture(n).Tip, !Own(n) && Agent(n) is { } a ? AgentIds.DisplayName(a) : null, .. marks.Select(m => m.Text),
            With(Files(n, open, true), "uncommitted"), With(Commits(n, true), "not merged"), With(Pushed(n, true), "not pushed"), open is null ? null : open.Value ? "open" : "closed"];
        return string.Join(", ", l.Where(x => !string.IsNullOrEmpty(x)));
    }

    // ---------- tooltips ----------

    public static string AgentTip(ItemAttribution a)
    {
        var l = new List<string> { a.Creator is null && a.Contributors.Count > 0 ? "Creator not known" : ItemText.Creator(a) };
        if (a.Creator?.At is { } at) l.Add(Format.Date(at));
        if (a.Creator?.ConversationTitle is { } t) l.Add("Chat: " + t);
        foreach (var c in a.Contributors.Take(4))
            l.Add(AgentIds.DisplayName(c.Agent) + ": " + (c.Commits > 0 && c.Edits > 0 ? ItemText.Count(c.Commits, "commit") + ", " + ItemText.Count(c.Edits, "edit")
                : c.Commits > 0 ? ItemText.Count(c.Commits, "commit") : c.Edits > 0 ? ItemText.Count(c.Edits, "edit") : "worked on it"));
        return string.Join("\n", l);
    }

    public static string Tip(TreeNode n, string title, RepoSnapshot s)
    {
        var l = new List<string> { title };
        if (n.Branch is { } b)
        {
            l.Add(ItemText.BranchState(b, s.LocalBranches.FirstOrDefault()));
            l.Add(b.CreatedAt is null ? "Creation date not known: git keeps it for about 90 days" : $"Created {Format.Date(b.CreatedAt)} ({Format.DateSourceText(b.CreatedSource)})");
            if (b.TipDate is not null) l.Add($"Last commit {Format.Date(b.TipDate)}: {b.TipSubject}");
            if (b.FormerNames.Count > 0) l.Add("Earlier name: " + string.Join(", ", b.FormerNames));
            foreach (var c in n.Children.Where(c => c.Worktree is not null)) l.Add("Checked out in " + c.Worktree!.Path);
        }
        else if (n.Worktree is { } w)
        {
            l.Add(w.Path);
            l.Add(Format.Files(w));
            if (w.Work?.NewestChange is { } t && w.Dirty) l.Add("Newest changed file: " + Format.Date(t));
            if (!w.IsMain && w.CreatedAt is not null) l.Add($"Created {Format.Date(w.CreatedAt)} ({Format.DateSourceText(w.CreatedSource)})");
        }
        else l.Add(Second(n));
        l.Add("Click for details");
        return string.Join("\n", l);
    }

    // ---------- groups and files ----------

    public static (string Name, string Tip) Group(TreeGroup g) => g switch
    {
        TreeGroup.LocalBranches => ("Local branches", "Your own branches from Settings. All other work is compared with them."),
        TreeGroup.OpenBranches => ("Not merged", "Branches with commits that are not in your local branches"),
        TreeGroup.MergedWithWork => ("Merged or empty, with open work", "The commits of these branches are in your local branches, or there are none. But the folder has uncommitted files or cannot be read, or a reset or rebase removed commits."),
        TreeGroup.DetachedWorktrees => ("Worktrees without a branch", "Folders of the repository in which no branch is checked out"),
        TreeGroup.MissingFolders => ("Worktree folders that cannot be read", "Git lists these worktrees, but AgentRepos cannot read their folders"),
        TreeGroup.Stashes => ("Stashes", "Changes that were put aside with 'git stash'"),
        TreeGroup.LeftFolders => ("Folders that git does not list any more", "The folder of a worktree stayed after git removed the worktree from its list. Git tools do not show the files in it."),
        TreeGroup.HiddenSnapshots => ("Hidden snapshots", "Commits that Codex saved outside of all branches. Normal git tools do not show them."),
        _ => ("Merged", "The work of these branches is in your local branches, or they have no commits. No uncommitted files are known.")
    };

    public static Mark Status(char c) => c switch
    {
        'A' => new("A", null, BadgeKind.Good, "Added"), 'D' => new("D", null, BadgeKind.Critical, "Deleted"), 'R' => new("R", null, BadgeKind.Info, "Renamed"),
        'U' => new("U", null, BadgeKind.Critical, "Conflict"), '?' => new("+", null, BadgeKind.Good, "New, not in git yet"), 'M' => new("M", null, BadgeKind.Warning, "Changed"), _ => new("" + c, null, BadgeKind.Info, "Changed")
    };
}
