using AgentRepos.AppParts;

namespace AgentRepos.Tests.AppParts;

public class TableWidthsTests
{
    [Theory]
    [InlineData("100 200", 300, "100 200")]
    [InlineData("50 400 100", 300, "50 150 100")]
    [InlineData("50 400 600", 450, "50 200 200")]
    [InlineData("500 500", 100, "80 80")] // the table scrolls
    [InlineData("30 500", 100, "30 80")]
    [InlineData("0 0", 100, "0 0")]
    public void The_widest_columns_give_room(string widths, double room, string fitted)
    {
        double[] w = [.. widths.Split(' ').Select(double.Parse)];
        TableWidths.Fit(w, room, 80);
        Assert.Equal(fitted, string.Join(" ", w));
    }
}
