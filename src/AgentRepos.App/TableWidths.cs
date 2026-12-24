namespace AgentRepos.AppParts;

static class TableWidths
{
    /// <summary>
    /// Makes the widest columns smaller until the table fits into <paramref name="room"/>. Small columns keep the width of their text.
    /// No column gets smaller than <paramref name="least"/>, so a table with many columns can stay too wide.
    /// </summary>
    public static void Fit(double[] widths, double room, double least)
    {
        if (widths.Sum() <= room) return;
        double rest = room;
        int left = widths.Length;
        foreach (var w in widths.Order().ToList())
        {
            if (w * left > rest) break;
            rest -= w;
            left--;
        }
        double most = Math.Max(least, rest / left);
        for (int i = 0; i < widths.Length; i++) widths[i] = Math.Min(widths[i], most);
    }
}
