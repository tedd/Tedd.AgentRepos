using AgentRepos.AppParts;

namespace AgentRepos.Tests.AppParts;

public sealed class WindowSizeTests
{
    [Theory]
    [InlineData(2560, 1392, 1.0)]
    [InlineData(2560, 1380, 1.25)]
    [InlineData(2880, 1704, 2.0)]
    [InlineData(3840, 2064, 2.5)]
    public void ThePageGetsTheSameWidthAtEachScale(int width, int height, double scale)
    {
        var area = new Box(0, 0, width, height);
        var (minW, minH) = WindowSize.Minimum(area, scale);
        Assert.InRange(minW / scale, 899, 901);
        Assert.InRange(minH / scale, 559, 561);
        var first = WindowSize.First(area, scale);
        Assert.InRange(first.Width / scale, 1290, 1501);
        Assert.InRange(first.X, 0, width - first.Width);
        Assert.InRange(first.Y, 0, height - first.Height);
    }

    [Fact]
    public void TheWindowIsNotLargerThanASmallDisplay()
    {
        var area = new Box(0, 0, 1280, 760);
        Assert.Equal((1280, 760), WindowSize.Minimum(area, 1.5));
        Assert.Equal(area, WindowSize.First(area, 1.5));
        Assert.Equal(area, WindowSize.Fit(new(0, 0, 3000, 2000), area, 1.5));
    }

    [Fact]
    public void TheLastPlaceIsKeptOrMovedToTheDisplay()
    {
        var area = new Box(1920, 0, 1920, 1032);
        Assert.Equal(new(2000, 50, 1400, 900), WindowSize.Fit(new(2000, 50, 1400, 900), area, 1));
        Assert.Equal(new(1920, 132, 1400, 900), WindowSize.Fit(new(-5000, 9000, 1400, 900), area, 1));
        Assert.Equal((1350, 840), (WindowSize.Fit(new(1920, 0, 900, 560), area, 1.5).Width, WindowSize.Fit(new(1920, 0, 900, 560), area, 1.5).Height)); // saved at 100 %
    }
}
