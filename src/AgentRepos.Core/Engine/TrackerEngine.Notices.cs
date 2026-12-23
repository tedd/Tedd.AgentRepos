using AgentRepos.Core.Model;
using AgentRepos.Core.Tracking;

namespace AgentRepos.Core.Engine;

public sealed partial class TrackerEngine
{
    /// <summary>Time to collect the parts of one action (branch, worktree, first commit) and to find the agent.</summary>
    static readonly TimeSpan NoticeDelay = TimeSpan.FromSeconds(4);
    /// <summary>An agent that commits every minute must not make a pop-up every minute.</summary>
    static readonly TimeSpan RepeatAfter = TimeSpan.FromMinutes(10);

    readonly Coalescer _notices;
    readonly Lock _noticeLock = new();
    readonly List<(RepoEntry Repo, ActivityEvent Event, bool CatchUp)> _waiting = [];
    readonly Dictionary<string, DateTimeOffset> _lastNotice = [];

    /// <summary>Raised when the activity list has new entries.</summary>
    public event Action? ActivityChanged;

    void AddEvents(RepoEntry e, IReadOnlyList<ActivityEvent> events, bool catchUp)
    {
        var saved = Index.AddActivity(events);
        lock (_noticeLock) foreach (var x in saved) _waiting.Add((e, x, catchUp));
        _notices.Request();
        ActivityChanged?.Invoke();
    }

    /// <summary>An agent writes its own record some seconds after git. Then the activity entry gets the name.</summary>
    void CompleteActivity(RepoEntry e)
    {
        bool any = false;
        foreach (var x in Index.GetUnattributedActivity(e.Config.Id, DateTimeOffset.UtcNow.AddDays(-1)))
            if (e.View.For(x.ItemKey).Creator is { Level: >= ClaimLevel.Probable } c) { Index.SetActivityAgent(x.Id, c.Agent, c.Level); any = true; }
        if (any) ActivityChanged?.Invoke();
    }

    Task SendNoticesAsync()
    {
        List<(RepoEntry Repo, ActivityEvent Event, bool CatchUp)> batch;
        lock (_noticeLock) { batch = [.. _waiting]; _waiting.Clear(); }
        var n = Settings.Current.Notifications;
        if (!n.Enabled) return Task.CompletedTask;
        var now = DateTimeOffset.UtcNow;

        var wanted = batch.Where(x => x.Repo.Config.Monitored && Wanted(n, x.Repo, x.Event)).ToList();
        var missed = wanted.Where(x => x.CatchUp).ToList();
        if (missed.Count > 0)
        {
            int repos = missed.Select(x => x.Repo).Distinct().Count();
            NoticeRaised?.Invoke(new("", "Changes while AgentRepos was closed", $"{ItemText.Count(missed.Count, "change")} in {ItemText.Count(repos, "repository", "repositories")}.", null, "activity", now, missed.Select(x => x.Event).ToList()));
        }
        foreach (var g in wanted.Where(x => !x.CatchUp).GroupBy(x => x.Repo))
        {
            if (g.Any(x => x.Event.Agent is null)) Reattribute(g.Key); // the agent's own record can be some seconds younger than the change
            var fresh = g.Select(x => WithAgent(g.Key, x.Event)).Where(x => !IsRepeat(x, now)).ToList();
            if (fresh.Count > 0) NoticeRaised?.Invoke(EventText.ToNotice(g.Key.Config, fresh, now));
        }
        return Task.CompletedTask;
    }

    static bool Wanted(NotificationSettings n, RepoEntry e, ActivityEvent x) => x.Kind switch
    {
        ActivityKind.BranchCreated => n.BranchCreated,
        // The user's own local branches move all the time.
        ActivityKind.BranchUpdated or ActivityKind.BranchPushed or ActivityKind.BranchRenamed or ActivityKind.BranchMerged => n.BranchUpdated && e.View.Snapshot.Branches.FirstOrDefault(b => b.Key == x.ItemKey) is not { IsLocalBranch: true },
        ActivityKind.WorktreeCreated => n.WorktreeCreated,
        ActivityKind.WorktreeDirty => n.WorktreeUpdated && x.ItemKey != ItemKeys.Worktree(""),
        ActivityKind.BranchDeleted or ActivityKind.WorktreeRemoved => n.Removed,
        _ => false
    };

    static ActivityEvent WithAgent(RepoEntry e, ActivityEvent x) =>
        x.Agent is null && e.View.For(x.ItemKey).Creator is { Level: >= ClaimLevel.Probable } c ? x with { Agent = c.Agent, AgentLevel = c.Level } : x;

    bool IsRepeat(ActivityEvent x, DateTimeOffset now)
    {
        if (x.Kind is not (ActivityKind.BranchUpdated or ActivityKind.WorktreeDirty or ActivityKind.BranchPushed)) return false;
        var key = x.RepoId + "|" + x.ItemKey;
        if (_lastNotice.TryGetValue(key, out var last) && now - last < RepeatAfter) return true;
        _lastNotice[key] = now;
        return false;
    }
}

/// <summary>Words for activity entries and pop-ups.</summary>
public static class EventText
{
    public static string Describe(ActivityEvent e) => e.Kind switch
    {
        ActivityKind.BranchCreated => "New branch " + e.Name,
        ActivityKind.BranchUpdated => e.Detail is null or SnapshotDiffer.LocalBranch ? "New commits in " + e.Name : e.Name + ": " + e.Detail,
        ActivityKind.BranchDeleted => "Branch deleted: " + e.Name,
        ActivityKind.BranchRenamed => "Branch renamed: " + (e.Detail ?? e.Name),
        ActivityKind.BranchMerged => "Merged: " + e.Name,
        ActivityKind.BranchPushed => "Pushed: " + e.Name,
        ActivityKind.WorktreeCreated => "New worktree " + e.Name,
        ActivityKind.WorktreeRemoved => "Worktree removed: " + e.Name,
        ActivityKind.WorktreeDirty => "Uncommitted changes in " + e.Name,
        ActivityKind.WorktreeClean => "No uncommitted changes any more in " + e.Name,
        _ => e.Name
    };

    public static string RouteOf(string repoId, string itemKey) => "repo/" + repoId + "?item=" + Uri.EscapeDataString(itemKey);

    public static Notice ToNotice(RepoConfig repo, IReadOnlyList<ActivityEvent> events, DateTimeOffset now)
    {
        // A worktree with a new branch is one action for the user.
        var newBranches = events.Select(SnapshotDiffer.BranchOf).OfType<string>().Select(ItemKeys.Branch).ToHashSet();
        var l = events.Where(e => !(e.Kind == ActivityKind.BranchCreated && newBranches.Contains(e.ItemKey))).ToList();
        if (l.Count == 0) l = [.. events];
        var agents = l.Select(e => e.Agent).OfType<string>().Distinct().ToList();
        var agent = agents.Count == 1 ? agents[0] : null;
        string who = agent is null ? "" : AgentIds.DisplayName(agent);
        if (l.Count == 1)
        {
            var e = l[0];
            string title = e.Kind switch
            {
                ActivityKind.BranchCreated => "New branch in ", ActivityKind.WorktreeCreated => "New worktree in ", ActivityKind.BranchDeleted => "Branch deleted in ",
                ActivityKind.WorktreeRemoved => "Worktree removed in ", ActivityKind.WorktreeDirty => "Uncommitted changes in ", ActivityKind.BranchMerged => "Branch merged in ", _ => "Branch updated in "
            } + repo.DisplayName;
            string text = e.Kind switch
            {
                ActivityKind.WorktreeCreated => SnapshotDiffer.BranchOf(e) ?? e.Name,
                ActivityKind.BranchUpdated or ActivityKind.WorktreeDirty when e.Detail is not null => e.Name + ": " + e.Detail,
                _ => e.Name
            };
            return new(repo.Id, title, who.Length > 0 ? who + ": " + text : text, agent, RouteOf(repo.Id, e.ItemKey), now, l);
        }
        var lines = l.Take(3).Select(Describe).ToList();
        if (l.Count > 3) lines.Add("and " + (l.Count - 3) + " more");
        return new(repo.Id, ItemText.Count(l.Count, "change") + " in " + repo.DisplayName, (who.Length > 0 ? who + ": " : "") + string.Join("; ", lines), agent, "repo/" + repo.Id, now, l);
    }
}
