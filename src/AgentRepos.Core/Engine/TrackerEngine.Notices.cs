using AgentRepos.Core.Model;
using AgentRepos.Core.Tracking;

namespace AgentRepos.Core.Engine;

public sealed partial class TrackerEngine
{
    /// <summary>An agent that commits every minute must not make a pop-up every minute.</summary>
    static readonly TimeSpan RepeatAfter = TimeSpan.FromMinutes(10);

    readonly Coalescer _notices;
    readonly Lock _noticeLock = new();
    /// <summary>Missed: the change is from the time when the app was closed.</summary>
    readonly List<(RepoEntry Repo, ActivityEvent Event, bool Missed)> _waiting = [];
    readonly Dictionary<string, DateTimeOffset> _lastNotice = [];
    DateTimeOffset? _watchedSince;

    /// <summary>Raised when the activity list has new entries.</summary>
    public event Action? ActivityChanged;

    int AddEvents(RepoEntry e, RepoSnapshot snap, IReadOnlyList<ActivityEvent> events, DateTimeOffset now)
    {
        if (events.Count == 0) return 0;
        var saved = Index.AddActivity(events);
        // If the computer stops now, the next start must not tell the same changes again.
        _saveSoon = true;
        lock (_noticeLock) foreach (var x in saved) _waiting.Add((e, x, IsMissed(x)));
        _notices.Request();
        return saved.Count;

        // A time from git or from a file tells on which side of the start a change is. A copied file can have an old time, so this counts only
        // in the first minutes. Without a time, a change belongs to the closed time as long as that is still read.
        bool IsMissed(ActivityEvent x)
        {
            var at = x.Kind is ActivityKind.WorktreeDirty or ActivityKind.WorktreeClean ? snap.Worktrees.FirstOrDefault(w => w.Key == x.ItemKey)?.Work?.NewestChange : x.At == now ? null : x.At;
            return at is { } t ? t < _startedAt && (e.CatchUp || now - _startedAt < _times.CatchUpLimit) : e.CatchUp;
        }
    }

    /// <summary>
    /// The changes from the closed time come in several scans: first the branches, then the merge tests and the folders that the journal names.
    /// Afterwards a repository is only watched, and each change is a new one.
    /// </summary>
    void EndCatchUp(DateTimeOffset now)
    {
        bool late = now - _startedAt > _times.CatchUpLimit, told = _watchedSince is { } w && now - w > _times.CatchUp, any = false;
        foreach (var e in Active())
            if (e is { CatchUp: true, FromCache: false } && (late || told && !e.Busy)) { e.CatchUp = false; any = true; }
        if (any) RaiseChanged();
        if (!IsCatchingUp(now)) lock (_noticeLock) if (_waiting.Exists(x => x.Missed)) _notices.Request();
    }

    /// <summary>A repository that cannot be read does not hold back the summary of the others.</summary>
    bool IsCatchingUp(DateTimeOffset now) => now - _startedAt <= _times.CatchUpLimit && Active().Any(e => e.CatchUp && (!e.FromCache || e.Busy));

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
        var now = DateTimeOffset.UtcNow;
        List<(RepoEntry Repo, ActivityEvent Event, bool Missed)> batch;
        // One summary for the closed time, thus it waits until everything is read.
        bool wait = IsCatchingUp(now);
        lock (_noticeLock) { batch = _waiting.FindAll(x => !(wait && x.Missed)); _waiting.RemoveAll(x => !(wait && x.Missed)); }
        var n = Settings.Current.Notifications;
        if (!n.Enabled) return Task.CompletedTask;

        var wanted = batch.Where(x => x.Repo.Config.Monitored && IsListed(x.Repo) && Wanted(n, x.Repo, x.Event)).ToList();
        var missed = wanted.Where(x => x.Missed).ToList();
        if (missed.Count > 0)
        {
            int repos = missed.Select(x => x.Repo).Distinct().Count();
            NoticeRaised?.Invoke(new("", "Changes while AgentRepos was closed", $"{ItemText.Count(missed.Count, "change")} in {ItemText.Count(repos, "repository", "repositories")}.", null, "activity", now, missed.Select(x => x.Event).ToList()));
        }
        foreach (var g in wanted.Where(x => !x.Missed).GroupBy(x => x.Repo))
        {
            if (g.Any(x => x.Event.Agent is null)) Reattribute(g.Key); // the agent's own record can be some seconds younger than the change
            var fresh = g.Where(x => !IsOver(x.Event, g.Key.View.Snapshot)).Select(x => WithAgent(g.Key, x.Event)).Where(x => !IsRepeat(x, g.Key.View.Snapshot, now)).ToList();
            if (fresh.Count > 0) NoticeRaised?.Invoke(EventText.ToNotice(g.Key.Config, fresh, now));
        }
        return Task.CompletedTask;
    }

    /// <summary>Windows can start the app without its window. Then only a pop-up tells that the settings are not the ones that the user made.</summary>
    void TellSettingsProblem()
    {
        if (Settings.LoadProblem is { } text && Settings.Current.Notifications.Enabled)
            NoticeRaised?.Invoke(new("", "The settings could not be read", text, null, "settings", DateTimeOffset.UtcNow, []));
    }

    static bool Wanted(NotificationSettings n, RepoEntry e, ActivityEvent x) => x.Kind switch
    {
        ActivityKind.BranchCreated => n.BranchCreated,
        // The user's own local branches move all the time.
        ActivityKind.BranchUpdated or ActivityKind.BranchPushed or ActivityKind.BranchRenamed or ActivityKind.BranchMerged => n.BranchUpdated && e.View.Snapshot.Branches.FirstOrDefault(b => b.Key == x.ItemKey) is not { IsLocalBranch: true },
        ActivityKind.WorktreeCreated => n.WorktreeCreated,
        ActivityKind.WorktreeDirty => n.WorktreeUpdated && x.ItemKey != ItemKeys.Worktree(""),
        // Commits on no branch are at risk in the main folder too.
        ActivityKind.WorktreeUpdated => n.WorktreeUpdated,
        ActivityKind.BranchDeleted or ActivityKind.WorktreeRemoved => n.Removed,
        _ => false
    };

    /// <summary>
    /// A pop-up waits some seconds for more changes. Meanwhile an agent can commit the files or delete its new branch, and the user would find nothing.
    /// The activity list has these changes too.
    /// </summary>
    static bool IsOver(ActivityEvent x, RepoSnapshot s) => s.State == RepoState.Ok && x.Kind switch
    {
        ActivityKind.WorktreeDirty => s.Worktrees.Any(w => w.Key == x.ItemKey && w.KnownClean),
        ActivityKind.BranchCreated => !s.Branches.Any(b => b.Key == x.ItemKey || b.FormerNames.Any(n => ItemKeys.Branch(n) == x.ItemKey)),
        ActivityKind.WorktreeCreated => !s.Worktrees.Any(w => w.Key == x.ItemKey && w.Missing != WorktreeMissing.Deleted),
        _ => false
    };

    static ActivityEvent WithAgent(RepoEntry e, ActivityEvent x) =>
        x.Agent is null && e.View.For(x.ItemKey).Creator is { Level: >= ClaimLevel.Probable } c ? x with { Agent = c.Agent, AgentLevel = c.Level } : x;

    bool IsRepeat(ActivityEvent x, RepoSnapshot s, DateTimeOffset now)
    {
        if (x.Kind is not (ActivityKind.BranchUpdated or ActivityKind.WorktreeDirty or ActivityKind.WorktreeUpdated or ActivityKind.BranchPushed)) return false;
        var key = RepeatKey(x, s);
        if (_lastNotice.TryGetValue(key, out var last) && now - last < RepeatAfter) return true;
        _lastNotice[key] = now;
        return false;
    }

    /// <summary>Commits on no branch and removed commits are easy to lose, so an earlier pop-up about other work of the item does not hide them.</summary>
    internal static string RepeatKey(ActivityEvent x, RepoSnapshot s)
    {
        var lost = s.Worktrees.FirstOrDefault(w => w.Key == x.ItemKey)?.DroppedTip ?? s.Branches.FirstOrDefault(b => b.Key == x.ItemKey)?.DroppedTip;
        return x.RepoId + "|" + x.ItemKey + (x.Kind == ActivityKind.WorktreeUpdated ? "|commits" : "") + "|" + lost;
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
        // Both new commits and commits that the folder left behind.
        ActivityKind.WorktreeUpdated => "Commits without a branch in " + e.Name,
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
                ActivityKind.WorktreeRemoved => "Worktree removed in ", ActivityKind.WorktreeDirty => "Uncommitted changes in ", ActivityKind.WorktreeUpdated => "Commits without a branch in ", ActivityKind.BranchMerged => "Branch merged in ", _ => "Branch updated in "
            } + repo.DisplayName;
            string text = e.Kind switch
            {
                ActivityKind.WorktreeCreated => SnapshotDiffer.BranchOf(e) ?? e.Name,
                ActivityKind.BranchUpdated or ActivityKind.WorktreeDirty or ActivityKind.WorktreeUpdated when e.Detail is not null => e.Name + ": " + e.Detail,
                _ => e.Name
            };
            return new(repo.Id, title, who.Length > 0 ? who + ": " + text : text, agent, RouteOf(repo.Id, e.ItemKey), now, l);
        }
        var lines = l.Take(3).Select(Describe).ToList();
        if (l.Count > 3) lines.Add("and " + (l.Count - 3) + " more");
        return new(repo.Id, ItemText.Count(l.Count, "change") + " in " + repo.DisplayName, (who.Length > 0 ? who + ": " : "") + string.Join("; ", lines), agent, "repo/" + repo.Id, now, l);
    }
}
