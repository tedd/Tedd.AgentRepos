namespace AgentRepos.AppParts;

/// <summary>Decisions about the entry that starts the app with Windows.</summary>
static class Autostart
{
    /// <summary>Windows starts the app without the variables of this process. So only the profile that a normal start uses may change the entry.</summary>
    /// <param name="data">AGENTREPOS_DATA in this process.</param>
    /// <param name="savedData">AGENTREPOS_DATA in the settings of Windows.</param>
    public static bool Allowed(bool demo, string? data, string? savedData) => !demo && string.Equals(data ?? "", savedData ?? "", StringComparison.OrdinalIgnoreCase);

    public static string EntryOf(string exe) => "\"" + exe + "\" --tray";

    /// <summary>Windows has its own switch for each entry (Settings, Apps, Startup). The app shows it but never changes it.</summary>
    /// <param name="approved">The value of the entry below "StartupApproved". Null: the user never used the switch.</param>
    public static bool IsOffInWindows(byte[]? approved) => approved is [var state, ..] && (state & 1) == 1;

    /// <summary>The entry points to an older copy of the exe, or it is gone.</summary>
    public static bool MustRepair(bool on, string? entry, string exe) => on && !string.Equals(entry, EntryOf(exe), StringComparison.OrdinalIgnoreCase);
}
