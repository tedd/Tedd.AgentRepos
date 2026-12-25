using System.Collections.Immutable;

namespace AgentRepos.Core.Model;

public sealed record AppSettings
{
    /// <summary>Version 2: the app ends when the window is closed, unless the user selects <see cref="CloseToTray"/>.</summary>
    public int Version { get; init; } = 2;
    public ImmutableList<RepoConfig> Repos { get; init; } = [];
    /// <summary>Agent id to on/off. A missing id means on.</summary>
    public ImmutableDictionary<string, bool> Agents { get; init; } = ImmutableDictionary<string, bool>.Empty;
    public NotificationSettings Notifications { get; init; } = new();
    /// <summary>"auto", "light" or "dark".</summary>
    public string Theme { get; init; } = "auto";
    public bool CloseToTray { get; init; }
    public bool StartWithWindows { get; init; }
    /// <summary>Work without a change for this time is "idle" and moves to the warning list.</summary>
    public int IdleHours { get; init; } = 24;
    /// <summary>Ask GitHub once a day for the newest version of the app.</summary>
    public bool LookForUpdates { get; init; } = true;
    /// <summary>The user does not want this version of the app. A later one is told again.</summary>
    public string? SkippedVersion { get; init; }

    public bool IsTracked(string agent) => !Agents.TryGetValue(agent, out var on) || on;
}

public sealed record RepoConfig
{
    public required string Id { get; init; }
    public required string Path { get; init; }
    public string? Name { get; init; }
    public bool Monitored { get; init; } = true;
    /// <summary>
    /// The branches that count as "home". Work that is in none of them is "not merged". The first one is the primary.
    /// Empty = automatic: main, else the default branch of origin, else master.
    /// </summary>
    public ImmutableList<string> LocalBranches { get; init; } = [];

    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? System.IO.Path.GetFileName(Path.TrimEnd('\\', '/')) : Name;
}

public sealed record NotificationSettings
{
    public bool Enabled { get; init; } = true;
    public bool BranchCreated { get; init; } = true;
    public bool BranchUpdated { get; init; } = true;
    public bool WorktreeCreated { get; init; } = true;
    public bool WorktreeUpdated { get; init; } = true;
    public bool Removed { get; init; }
}
