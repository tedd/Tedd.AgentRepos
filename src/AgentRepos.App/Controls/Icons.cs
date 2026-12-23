namespace AgentRepos.App.Controls;

/// <summary>The pictures of the app: lines on a field of 16 x 16.</summary>
static class Icons
{
    public static readonly Dictionary<string, string> Paths = new()
    {
        ["overview"] = "M2.5 2.5h4.5v4.5h-4.5zM9 2.5h4.5v4.5h-4.5zM2.5 9h4.5v4.5h-4.5zM9 9h4.5v4.5h-4.5z",
        ["todo"] = "M2 4l1.3 1.3L5.6 3M2 11l1.3 1.3L5.6 10M8 4.3h6M8 11.3h6",
        ["chat"] = "M2.5 3h11v8h-6l-3 2.6V11h-2z",
        ["activity"] = "M1.8 8.5h2.8l2-5 2.8 9 2-4h2.8",
        ["settings"] = "M2 4.5h6M11.5 4.5H14M2 11.5h2.5M8 11.5h6M9.7 2.8v3.4M6.2 9.8v3.4",
        ["repo"] = "M3 2.5h9.5v11H4.5A1.5 1.5 0 0 1 3 12zM3 12a1.5 1.5 0 0 1 1.5-1.5h8",
        ["branch"] = "M4.5 5.5v5M4.5 10c0-2.5 7-1.5 7-4.5M4.5 2.5a1.5 1.5 0 1 0 0 3 1.5 1.5 0 0 0 0-3zM4.5 10.5a1.5 1.5 0 1 0 0 3 1.5 1.5 0 0 0 0-3zM11.5 2.5a1.5 1.5 0 1 0 0 3 1.5 1.5 0 0 0 0-3z",
        ["worktree"] = "M1.8 4v8.5h12.4V5.3H8L6.5 3.5H1.8zM8 8v2.5M6.7 9.3h2.6",
        ["folder"] = "M1.8 4v8.5h12.4V5.3H8L6.5 3.5H1.8z",
        ["stash"] = "M2 9.5h3.5l1 1.5h3l1-1.5H14M2 9.5L4 3h8l2 6.5V13H2z",
        ["ghost"] = "M3.5 13.5V7a4.5 4.5 0 0 1 9 0v6.5l-1.5-1-1.5 1-1.5-1-1.5 1-1.5-1zM6.3 7v.1M9.7 7v.1",
        ["warning"] = "M8 2.2L14.3 13H1.7zM8 6.3v3.2M8 11.3v.1",
        ["alert"] = "M8 1.8a6.2 6.2 0 1 0 0 12.4A6.2 6.2 0 0 0 8 1.8zM8 4.8v3.8M8 11v.1",
        ["info"] = "M8 1.8a6.2 6.2 0 1 0 0 12.4A6.2 6.2 0 0 0 8 1.8zM8 7.3v3.9M8 4.9V5",
        ["check"] = "M3 8.5l3.2 3.2L13 4.8", ["close"] = "M4 4l8 8M12 4l-8 8", ["plus"] = "M8 3v10M3 8h10", ["search"] = "M7 2.5a4.5 4.5 0 1 0 0 9 4.5 4.5 0 0 0 0-9zM10.3 10.3l3.4 3.4",
        ["chevron"] = "M6 3.5L10.5 8 6 12.5", ["down"] = "M3.5 6L8 10.5 12.5 6", ["up"] = "M3.5 10L8 5.5 12.5 10",
        ["refresh"] = "M13.2 8a5.2 5.2 0 1 1-1.6-3.7M13.5 2v3h-3", ["copy"] = "M5.5 5.5h8v8h-8zM10.5 5.5v-3h-8v8h3", ["external"] = "M9 2.5h4.5V7M13.3 2.7L7.5 8.5M11 9.5v4H2.5V5h4",
        ["clock"] = "M8 1.8a6.2 6.2 0 1 0 0 12.4A6.2 6.2 0 0 0 8 1.8zM8 4.5V8l2.5 1.5", ["push"] = "M8 13V4M4.2 7.5L8 3.7l3.8 3.8M3 2h10", ["trash"] = "M3 4.5h10M6 4.5v-2h4v2M4.5 4.5l.5 9h6l.5-9",
        ["file"] = "M4 2h5l3 3v9H4zM9 2v3h3", ["broom"] = "M13.5 2.5l-5 5M5.5 7l3.5 3.5-2 3.5H2.5l1-4z", ["link"] = "M6.5 9.5l3-3M7 4.5l1.8-1.8a2.8 2.8 0 0 1 4 4L11 8.5M9 11.5l-1.8 1.8a2.8 2.8 0 0 1-4-4L5 7.5",
        ["commit"] = "M8 5.3a2.7 2.7 0 1 0 0 5.4 2.7 2.7 0 0 0 0-5.4zM1.5 8h3.8M10.7 8h3.8", ["merge"] = "M4.5 5.5v5M4.5 5.5c.5 3 3 3 5.5 3M4.5 2.5a1.5 1.5 0 1 0 0 3 1.5 1.5 0 0 0 0-3zM4.5 10.5a1.5 1.5 0 1 0 0 3 1.5 1.5 0 0 0 0-3zM11.5 7a1.5 1.5 0 1 0 0 3 1.5 1.5 0 0 0 0-3z",
        ["back"] = "M13.5 8H3M7 3.5L2.5 8 7 12.5", ["more"] = "M3.5 8h.1M8 8h.1M12.5 8h.1"
    };

    public static readonly Dictionary<string, string> Agents = new()
    {
        [AgentIds.Claude] = "M8 2v12M2 8h12M3.8 3.8l8.4 8.4M12.2 3.8l-8.4 8.4",
        [AgentIds.Codex] = "M3 4.5L6.5 8 3 11.5M8.5 11.5H13",
        [AgentIds.Antigravity] = "M3 13L8 3l5 10M5 9.7h6",
        [AgentIds.Cursor] = "M4 2.5l8.5 5.2-4 1.2-1.8 4z"
    };
}
