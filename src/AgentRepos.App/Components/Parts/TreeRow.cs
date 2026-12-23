using AgentRepos.Core.Engine;
using AgentRepos.Core.Model;
using AgentRepos.Core.Tracking;

namespace AgentRepos.App.Components.Parts;

public enum Guide { None, Line, Tee, End }

/// <summary>One visible line of the tree: a group title, an item, or a changed file.</summary>
/// <param name="Open">Null when there is nothing to open.</param>
public sealed record TreeRow(string Id, TreeGroup Group, int Count, TreeNode? Node, ChangedFile? File, string? MoreFiles, IReadOnlyList<Guide> Guides, bool? Open);

/// <summary>Turns the tree into the lines that are visible with the current filter.</summary>
public static class TreeRows
{
    const int MaxFiles = 40;

    public static (List<TreeRow> Rows, int Attention, int Total) Make(IReadOnlyList<TreeSection> sections, RepoView view, bool all, IReadOnlySet<string> agents, string text, Func<string, bool> toggled)
    {
        var rows = new List<TreeRow>();
        int attention = 0, total = 0;

        bool Fits(TreeNode n) =>
            (agents.Count == 0 || n.Attribution.Creator is { } c && agents.Contains(c.Agent) || n.Attribution.Contributors.Any(x => agents.Contains(x.Agent)))
            && (text.Length == 0 || Has(n.Branch?.Name) || Has(n.Worktree?.Path) || Has(n.Stash?.Message) || Has(n.Hidden?.Subject) || n.Branch?.FormerNames.Any(Has) == true);
        bool Has(string? s) => s?.Contains(text, StringComparison.OrdinalIgnoreCase) == true;
        bool filtered = agents.Count > 0 || text.Length > 0;
        // An item stays visible when something below it is visible.
        bool Shown(TreeNode n) => (all || n.NeedsAttention) && (!filtered || Fits(n)) || n.Children.Any(Shown);

        void Add(TreeNode n, TreeGroup g, List<Guide> above, bool last, bool root)
        {
            var kids = n.Children.Where(c => all || Shown(c) || c.Worktree is not null).ToList();
            var files = n.Worktree?.Work?.Files ?? [];
            bool? open = files.Count > 0 ? toggled(n.Key) : kids.Count > 0 ? !toggled(n.Key) : null;
            var own = root ? new List<Guide>() : [.. above, last ? Guide.End : Guide.Tee];
            rows.Add(new(n.Key, g, 0, n, null, null, own, open));
            if (open != true) return;
            var below = root ? new List<Guide>() : [.. above, last ? Guide.None : Guide.Line];
            for (int i = 0; i < kids.Count; i++) Add(kids[i], g, below, i == kids.Count - 1, false);
            int shown = Math.Min(files.Count, MaxFiles);
            for (int i = 0; i < shown; i++) rows.Add(new(n.Key + "|" + files[i].Path, g, 0, null, files[i], null, [.. below, Guide.None], null));
            if (n.Worktree?.Work is { } w && w.Total > shown) rows.Add(new(n.Key + "|more", g, 0, null, null, $"and {w.Total - shown} more files", [.. below, Guide.None], null));
        }

        foreach (var (group, nodes) in sections)
        {
            // A branch and the folder in which it is checked out are one item.
            void Count(IReadOnlyList<TreeNode> l)
            {
                foreach (var n in l)
                {
                    total++;
                    if (n.AtRisk || n.Branch is { HasOpenWork: true } || n.Children.Any(c => c.Worktree is not null && c.AtRisk)) attention++;
                    Count([.. n.Children.Where(c => c.Worktree is null)]);
                }
            }
            Count(nodes);
            var visible = nodes.Where(Shown).ToList();
            if (visible.Count == 0) continue;
            var key = "group:" + group;
            // The merged branches are the long and harmless part. They start closed.
            bool open = group == TreeGroup.MergedBranches && !filtered ? toggled(key) : !toggled(key);
            rows.Add(new(key, group, visible.Count, null, null, null, [], open));
            if (open) for (int i = 0; i < visible.Count; i++) Add(visible[i], group, [], i == visible.Count - 1, true);
        }
        return (rows, attention, total);
    }
}
