namespace AgentRepos.Core.Model;

/// <summary>Stable ids of the coding agents. The ids are stored in the index, so never rename one.</summary>
public static class AgentIds
{
    public const string Claude = "claude", Codex = "codex", Antigravity = "antigravity", Cursor = "cursor";

    /// <summary>Agents that leave branches behind but whose conversations are not read. Shown by name only.</summary>
    public const string Jules = "jules", OpenCode = "opencode", Copilot = "copilot";

    /// <summary>The agents that the user can switch on and off in Settings, in display order.</summary>
    public static readonly IReadOnlyList<string> Trackable = [Claude, Codex, Antigravity, Cursor];

    public static string DisplayName(string id) => id switch
    {
        Claude => "Claude", Codex => "Codex", Antigravity => "Antigravity", Cursor => "Cursor",
        Jules => "Jules", OpenCode => "OpenCode", Copilot => "Copilot", _ => id
    };
}
