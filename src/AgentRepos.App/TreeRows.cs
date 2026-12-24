using AgentRepos.Core.Engine;
using AgentRepos.Core.Model;
using AgentRepos.Core.Tracking;

namespace AgentRepos.AppParts;

/// <summary>One visible line of the tree: a group title, an item, a changed file, or the number of files that are not in the list.</summary>
/// <param name="Node">Null for a group title and for a folder that git does not list. For a file it is the worktree.</param>
/// <param name="Guides">The connector lines, one character for each level: '│' goes on, '├' has a branch to this line, '└' ends here, ' ' has no line.</param>
/// <param name="Open">Null when there is nothing to open.</param>
/// <param name="Left">A folder that git does not list. The repository knows nothing of it, so it comes from the to-do list.</param>
public sealed record TreeRow(string Id, TreeGroup Group, int Count, TreeNode? Node, ChangedFile? File, int MoreFiles, string Guides, bool? Open, TodoItem? Left = null);

/// <summary>Turns the tree into the lines that are visible with the current filter.</summary>
public static class TreeRows
{
    const int MaxFiles = 40;

    /// <param name="toggled">True for a key that the user opened or closed, against the state at the start.</param>
    /// <param name="left">Folders of this repository that git does not list.</param>
    public static (List<TreeRow> Rows, int Attention, int Total) Make(IReadOnlyList<TreeSection> sections, IReadOnlyList<TodoItem> left, bool all, IReadOnlySet<string> agents, string text, Func<string, bool> toggled)
    {
        var rows = new List<TreeRow>();
        int attention = 0, total = 0;

        bool By(ItemAttribution a) => agents.Count == 0 || a.Creator is { } c && agents.Contains(c.Agent) || a.Contributors.Any(x => agents.Contains(x.Agent));
        bool Fits(TreeNode n) => By(n.Attribution)
            && (text.Length == 0 || Has(n.Branch?.Name) || Has(n.Worktree?.Path) || Has(n.Stash?.Message) || Has(n.Hidden?.Subject) || n.Branch?.FormerNames.Any(Has) == true);
        bool Has(string? s) => s?.Contains(text, StringComparison.OrdinalIgnoreCase) == true;
        bool filtered = agents.Count > 0 || text.Length > 0;
        // An item stays visible when something below it is visible.
        bool Shown(TreeNode n) => (all || n.NeedsAttention) && (!filtered || Fits(n)) || n.Children.Any(Shown);

        // A branch that grew from another one stands below it and counts too, as in the overview.
        int Items(TreeNode n) => 1 + n.Children.Where(c => c.Worktree is null && Shown(c)).Sum(Items);

        void Add(TreeNode n, TreeGroup g, string above, bool last, bool root)
        {
            var kids = n.Children.Where(c => all || Shown(c) || c.Worktree is not null).ToList();
            var files = n.Worktree?.Work?.Files ?? [];
            bool? open = files.Count > 0 ? toggled(n.Key) : kids.Count > 0 ? !toggled(n.Key) : null;
            rows.Add(new(n.Key, g, 0, n, null, 0, root ? "" : above + (last ? '└' : '├'), open));
            if (open != true) return;
            var below = root ? "" : above + (last ? ' ' : '│');
            for (int i = 0; i < kids.Count; i++) Add(kids[i], g, below, i == kids.Count - 1, false);
            foreach (var f in files.Take(MaxFiles)) rows.Add(new(n.Key + "|" + f.Path, g, 0, n, f, 0, below, null));
            if (n.Worktree?.Work is { } w && w.Total > Math.Min(files.Count, MaxFiles)) rows.Add(new(n.Key + "||more", g, 0, n, null, w.Total - Math.Min(files.Count, MaxFiles), below, null));
        }

        // They are the work that is easiest to miss, so they stand above the merged branches.
        void AddLeft()
        {
            total += left.Count;
            attention += left.Count(t => t.State != TodoState.Done);
            var visible = left.Where(t => (all || t.State != TodoState.Done) && By(t.Attribution) && (text.Length == 0 || Has(t.Path))).ToList();
            left = [];
            if (visible.Count == 0) return;
            var key = "group:" + TreeGroup.LeftFolders;
            bool open = !toggled(key);
            rows.Add(new(key, TreeGroup.LeftFolders, visible.Count, null, null, 0, "", open));
            if (open) rows.AddRange(visible.Select(t => new TreeRow(t.ItemKey, TreeGroup.LeftFolders, 0, null, null, 0, "", null, t)));
        }

        foreach (var (group, items) in sections)
        {
            if (group == TreeGroup.MergedBranches) AddLeft();
            // The list of stashes can have the same commit two times. It is the same work.
            var nodes = items.DistinctBy(n => n.Key).ToList();
            // A branch and the folder in which it is checked out are one item.
            void Count(IReadOnlyList<TreeNode> l)
            {
                foreach (var n in l)
                {
                    total++;
                    if (n.IsOpen || n.Children.Any(c => c.Worktree is not null && c.IsOpen)) attention++;
                    Count([.. n.Children.Where(c => c.Worktree is null)]);
                }
            }
            Count(nodes);
            var visible = nodes.Where(Shown).ToList();
            if (visible.Count == 0) continue;
            var key = "group:" + group;
            // The merged branches without other work are the long and harmless part. They start closed.
            bool open = group == TreeGroup.MergedBranches && !filtered ? toggled(key) : !toggled(key);
            rows.Add(new(key, group, visible.Sum(Items), null, null, 0, "", open));
            if (open) for (int i = 0; i < visible.Count; i++) Add(visible[i], group, "", i == visible.Count - 1, true);
        }
        AddLeft();
        return (rows, attention, total);
    }
}
