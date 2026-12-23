using AgentRepos.Core.Monitoring;

namespace AgentRepos.Tests.Monitoring;

public sealed class VolumePathTests
{
    [Fact]
    public void Paths_that_do_not_exist_are_resolved_from_the_parent_that_does()
    {
        using var dir = new TestFolder();
        var volume = Path.GetPathRoot(dir.Path)!;
        var known = VolumePath.Of(dir.Path)!.Value;
        Assert.Equal(volume, known.Volume);
        Assert.Equal(dir.Path[2..], known.Relative, ignoreCase: true);
        Assert.Equal(known with { Relative = known.Relative + @"\not\there" }, VolumePath.Of(dir.Path.Replace('\\', '/').ToUpperInvariant() + "/not/there/"));
        Assert.Equal(new(volume, ""), VolumePath.Of(volume));
        Assert.Equal(volume, VolumePath.Of(volume)!.Value.Full);
        Assert.Equal(dir.Path, known.Full, ignoreCase: true);
    }

    [Fact]
    public void Network_paths_are_split_without_a_call_to_the_server()
    {
        var p = VolumePath.Of(@"\\server.invalid\share\folder\repo")!.Value;
        Assert.Equal((@"\\server.invalid\share\", @"\folder\repo", @"\\server.invalid\share\folder\repo"), (p.Volume, p.Relative, p.Full));
        Assert.True(VolumePath.IsNetwork(p.Volume));
        Assert.Equal("", VolumePath.Of(@"\\server.invalid\share")!.Value.Relative);
    }

    [Theory] [InlineData("")] [InlineData("relative/path")]
    public void Other_text_is_no_path(string text) => Assert.Null(VolumePath.Of(text));

    [Theory] [InlineData(null)] [InlineData("1|x|2|3")] [InlineData("1|1|2|-3")] [InlineData("2|1|2|3")] [InlineData("1|1|2")]
    public void Damaged_positions_are_no_position(string? text) => Assert.Null(JournalPosition.Parse(text));

    [Fact]
    public void A_position_survives_the_text_form()
    {
        var p = new JournalPosition(ulong.MaxValue, 0x1234, 987654321012);
        Assert.Equal(p, JournalPosition.Parse(p.ToString()));
    }
}
