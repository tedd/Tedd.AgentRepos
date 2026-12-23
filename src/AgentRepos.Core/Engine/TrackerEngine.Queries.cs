using AgentRepos.Core.Git;
using AgentRepos.Core.Model;
using AgentRepos.Core.Storage;
using AgentRepos.Core.Tracking;

namespace AgentRepos.Core.Engine;

public sealed partial class TrackerEngine
{
    const int MaxCommits = 200;

    // ---------- list of repositories ----------

    /// <summary>Adds folders to the list. A linked worktree or a subfolder adds its main checkout.</summary>
    public async Task<AddResult> AddReposAsync(IEnumerable<string> paths, CancellationToken ct = default)
    {
        var problems = new List<string>();
        var found = new List<RepoConfig>();
        int known = 0;
        foreach (var p in paths)
        {
            var id = await _git.IdentifyAsync(p, ct);
            if (id.State is RepoState.NotAGitRepository or RepoState.Missing or RepoState.Error) { problems.Add($"{p}: {(id.State == RepoState.NotAGitRepository ? "This folder is not in a git repository." : id.Error ?? "The folder does not exist.")}"); continue; }
            found.Add(new RepoConfig { Id = Guid.NewGuid().ToString("N")[..12], Path = id.MainPath.Length > 0 ? id.MainPath : p });
        }
        int added = 0;
        Settings.Update(s =>
        {
            var keys = s.Repos.Select(r => PathNorm.Key(r.Path)).ToHashSet();
            var list = s.Repos;
            foreach (var r in found) if (keys.Add(PathNorm.Key(r.Path))) { list = list.Add(r); added++; } else known++;
            return added == 0 ? s : s with { Repos = list };
        });
        return new(added, known, problems);
    }

    public void RemoveRepo(string id) => Settings.Update(s => s with { Repos = s.Repos.RemoveAll(r => r.Id == id) });

    public void UpdateRepo(string id, Func<RepoConfig, RepoConfig> change) => Settings.Update(s =>
    {
        int i = s.Repos.FindIndex(r => r.Id == id);
        return i < 0 ? s : s with { Repos = s.Repos.SetItem(i, change(s.Repos[i])) };
    });

    public Task<IReadOnlyList<string>> FindRepositoriesAsync(string folder, CancellationToken ct) => _git.FindRepositoriesAsync(folder, 5, ct);

    /// <summary>Repositories where agents worked and that are not in the list. Reads only .git files, starts no git process.</summary>
    public Task<IReadOnlyList<RepoSuggestion>> GetSuggestionsAsync() => Task.Run<IReadOnlyList<RepoSuggestion>>(() =>
    {
        var known = Settings.Current.Repos.Select(r => PathNorm.Key(r.Path)).ToHashSet();
        var by = new Dictionary<string, (string Path, int Count, DateTimeOffset? Last, HashSet<string> Agents)>();
        var tracked = TrackedAgents;
        foreach (var (folder, agent, count, last) in Index.GetFoldersWithoutRepo())
        {
            if (!tracked.Contains(agent) || FindMainCheckout(folder) is not { } main) continue;
            var key = PathNorm.Key(main);
            if (known.Contains(key)) continue;
            var v = by.GetValueOrDefault(key, (main, 0, null, []));
            v.Agents.Add(agent);
            by[key] = (v.Path, v.Count + count, v.Last is null || last > v.Last ? last : v.Last, v.Agents);
        }
        return by.Values.OrderByDescending(v => v.Last).Select(v => new RepoSuggestion(v.Path, v.Count, v.Last, AgentIds.Trackable.Where(v.Agents.Contains).ToList())).ToList();
    });

    /// <summary>Goes up to the folder with ".git". For a linked worktree the answer is the main checkout.</summary>
    internal static string? FindMainCheckout(string folder)
    {
        try
        {
            for (var d = new DirectoryInfo(PathNorm.Native(folder) is { Length: > 0 } n ? n : folder); d is not null; d = d.Parent)
            {
                var git = Path.Combine(d.FullName, ".git");
                if (Directory.Exists(git)) return File.Exists(Path.Combine(git, "HEAD")) ? d.FullName : null;
                if (!File.Exists(git)) continue;
                var line = File.ReadLines(git).FirstOrDefault() ?? "";
                if (!line.StartsWith("gitdir:", StringComparison.Ordinal)) return null;
                var target = Path.GetFullPath(line[7..].Trim(), d.FullName);
                int i = target.Replace('\\', '/').LastIndexOf("/.git/worktrees/", StringComparison.OrdinalIgnoreCase);
                return i > 0 && Directory.Exists(target[..i]) ? target[..i] : null;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
        return null;
    }

    // ---------- one item ----------

    public async Task<ItemDetails?> GetDetailsAsync(string repoId, string itemKey, CancellationToken ct)
    {
        if (GetRepo(repoId) is not { } view) return null;
        var s = view.Snapshot;
        var branch = s.Branches.FirstOrDefault(b => b.Key == itemKey);
        var worktree = s.Worktrees.FirstOrDefault(w => w.Key == itemKey);
        if (branch is null && worktree?.Branch is { } wb) branch = s.Branches.FirstOrDefault(b => b.Name == wb);
        else if (branch is not null) worktree = s.WorktreeOf(branch);
        var stash = s.Stashes.FirstOrDefault(x => ItemKeys.Stash(x.Oid) == itemKey);
        var hidden = s.Hidden.FirstOrDefault(x => ItemKeys.Hidden(x.Ref) == itemKey);
        if (branch is null && worktree is null && stash is null && hidden is null) return null;

        IReadOnlyList<CommitInfo> commits = [];
        string? problem = null;
        string? tip = hidden?.Oid ?? (stash is not null || branch is { IsLocalBranch: true } ? null : branch?.Tip ?? (worktree is { Detached: true } ? worktree.Head : null));
        if (tip is { Length: > 0 })
            try { commits = await _git.ReadCommitsAsync(s, tip, MaxCommits + 1, ct); }
            catch (Exception e) when (e is not OperationCanceledException) { problem = e.Message; AppLog.Warn("commits", e.Message); }

        return await Task.Run(() =>
        {
            var a = Join(view, branch, worktree, itemKey);
            var commitAgents = new Dictionary<string, string>();
            var claims = Index.GetCommitClaims(commits.Select(c => c.Oid).ToList());
            foreach (var c in claims) commitAgents.TryAdd(c.Sha, c.Agent);

            var fileAgents = new Dictionary<string, string>();
            if (worktree is { Exists: true, Work.Files: { Count: > 0 } files })
            {
                var root = PathNorm.Key(worktree.Path);
                var editors = Index.GetLastEditors(files.Select(f => root + "/" + f.Path.ToLowerInvariant()).ToList());
                foreach (var f in files) if (editors.TryGetValue(root + "/" + f.Path.ToLowerInvariant(), out var ed)) fileAgents[f.Path] = ed.Agent;
            }

            return new ItemDetails
            {
                Repo = view, ItemKey = itemKey, Branch = branch, Worktree = worktree, Stash = stash, Hidden = hidden, Attribution = a,
                Commits = commits.Take(MaxCommits).ToList(), CommitsCut = commits.Count > MaxCommits, CommitAgents = commitAgents, FileAgents = fileAgents,
                Conversations = FindConversations(a, claims, worktree, s),
                PullRequests = branch is null ? [] : Index.GetPullRequests().Where(p => p.Branch == branch.Name && SameRepository(p, s)).DistinctBy(p => p.Url).ToList(),
                DeletionRisk = worktree is null ? null : Index.GetAgentWorktrees().Where(w => w.PathKey == PathNorm.Key(worktree.Path)).Max(w => w.DeletionRisk),
                Problem = problem
            };
        }, ct);
    }

    /// <summary>The dialog shows a branch together with its worktree, so it needs the evidence for both.</summary>
    static ItemAttribution Join(RepoView view, BranchInfo? branch, WorktreeInfo? worktree, string itemKey)
    {
        var a = view.For(itemKey);
        var other = itemKey.StartsWith("branch:", StringComparison.Ordinal) ? worktree?.Key : branch?.Key;
        if (other is null) return a;
        var b = view.For(other);
        return a with
        {
            Creator = a.Creator ?? b.Creator,
            RunnerUp = a.Creator is null ? b.RunnerUp : a.RunnerUp,
            Contributors = a.Contributors.Concat(b.Contributors).GroupBy(c => (c.Agent, c.ConversationId)).Select(g => g.Aggregate((x, y) => x with { Commits = Math.Max(x.Commits, y.Commits), Edits = Math.Max(x.Edits, y.Edits), First = x.First < y.First ? x.First : y.First ?? x.First, Last = x.Last > y.Last ? x.Last : y.Last ?? x.Last })).ToList(),
            Evidence = a.Evidence.Concat(b.Evidence).DistinctBy(e => (e.Agent, e.Text)).ToList(),
            LastAgentActivity = a.LastAgentActivity > b.LastAgentActivity ? a.LastAgentActivity : b.LastAgentActivity ?? a.LastAgentActivity
        };
    }

    List<RelatedConversation> FindConversations(ItemAttribution a, IReadOnlyList<CommitClaimRow> claims, WorktreeInfo? worktree, RepoSnapshot s)
    {
        var words = new Dictionary<long, List<string>>();
        void Say(long? id, string text) { if (id is { } i) { if (!words.TryGetValue(i, out var l)) words[i] = l = []; if (!l.Contains(text)) l.Add(text); } }
        if (a.Creator is { } c) Say(c.ConversationId, c.Level == ClaimLevel.Certain ? "created it" : "probably created it");
        foreach (var g in claims.GroupBy(x => x.ConversationId)) Say(g.Key, ItemText.Count(g.Select(x => x.Sha).Distinct().Count(), "commit"));
        if (worktree is { IsMain: false })
        {
            var key = PathNorm.Key(worktree.Path);
            var nested = s.Worktrees.Select(w => PathNorm.Key(w.Path)).Where(k => k != key && PathNorm.IsUnder(k, key)).ToList();
            foreach (var e in Index.GetEdits(key, nested)) Say(e.ConversationId, ItemText.Count(e.Count, "edit") + " in " + ItemText.Count(e.Paths, "file"));
            foreach (var e in Index.GetSessions(key, nested)) if (!words.ContainsKey(e.ConversationId)) Say(e.ConversationId, "worked in this folder");
        }
        foreach (var p in a.Contributors) if (p.ConversationId is { } id && !words.ContainsKey(id)) Say(id, p.Commits > 0 ? ItemText.Count(p.Commits, "commit") : p.Edits > 0 ? ItemText.Count(p.Edits, "edit") : "worked on it");
        foreach (var e in a.Evidence) if (e.ConversationId is { } id && !words.ContainsKey(id)) Say(id, "is evidence");
        return words.Select(w => (Row: Index.GetConversation(w.Key), Text: string.Join(", ", w.Value))).Where(x => x.Row is not null)
            .Select(x => new RelatedConversation(x.Row!, char.ToUpperInvariant(x.Text[0]) + x.Text[1..])).OrderByDescending(x => x.Row.LastActiveAt).Take(50).ToList();
    }

    static bool SameRepository(PullRequestRow p, RepoSnapshot s) =>
        p.Repository is null || IndexStore.UrlKey(s.RemoteUrl) is not { } u || u.EndsWith("/" + p.Repository.ToLowerInvariant(), StringComparison.Ordinal);
}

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
}
