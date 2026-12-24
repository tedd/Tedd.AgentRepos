using AgentRepos.AppParts;

namespace AgentRepos.Tests.AppParts;

/// <summary>Only the decisions. The registry is not used here.</summary>
public sealed class AutostartTests
{
    const string Exe = @"C:\Apps\AgentRepos 2\AgentRepos.exe", Entry = "\"C:\\Apps\\AgentRepos 2\\AgentRepos.exe\" --tray";

    [Theory]
    [InlineData(true, null, true)]
    [InlineData(true, "\"C:\\Apps\\AgentRepos 1\\AgentRepos.exe\" --tray", true)]
    [InlineData(true, Entry, false)]
    [InlineData(true, "\"c:\\apps\\agentrepos 2\\agentrepos.exe\" --tray", false)]
    [InlineData(false, null, false)]
    [InlineData(false, "\"C:\\Apps\\AgentRepos 1\\AgentRepos.exe\" --tray", false)]
    public void AnOldEntryIsRepaired(bool on, string? entry, bool repair)
    {
        Assert.Equal(Entry, Autostart.EntryOf(Exe));
        Assert.Equal(repair, Autostart.MustRepair(on, entry, Exe));
    }

    [Theory]
    [InlineData(null, false)] // the user never used the switch
    [InlineData(new byte[0], false)]
    [InlineData(new byte[] { 2, 0, 0, 0 }, false)]
    [InlineData(new byte[] { 6, 0, 0, 0 }, false)]
    [InlineData(new byte[] { 3, 0, 0, 0, 9 }, true)]
    [InlineData(new byte[] { 7, 0, 0, 0 }, true)]
    public void TheSwitchOfWindowsIsShown(byte[]? state, bool off) => Assert.Equal(off, Autostart.IsOffInWindows(state));

    [Theory]
    [InlineData(false, null, null, true)]
    [InlineData(false, "", null, true)]
    [InlineData(true, null, null, false)] // demo data
    [InlineData(false, @"D:\Second", null, false)]
    [InlineData(false, null, @"D:\Mine", false)]
    [InlineData(false, @"D:\Mine", @"d:\mine", true)] // the user moved the data for all starts
    public void OnlyTheNormalProfileChangesTheEntry(bool demo, string? data, string? saved, bool allowed) => Assert.Equal(allowed, Autostart.Allowed(demo, data, saved));
}
