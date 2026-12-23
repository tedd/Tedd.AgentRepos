namespace AgentRepos.AppParts;

readonly record struct Box(int X, int Y, int Width, int Height);

/// <summary>Sizes of the window. AppWindow counts in pixels of the screen, but the page needs a width in pixels of 96 dpi. The scale is 2 for 200 %.</summary>
static class WindowSize
{
    /// <param name="area">Work area of the display.</param>
    public static (int Width, int Height) Minimum(Box area, double scale) => (Math.Min((int)(900 * scale), area.Width), Math.Min((int)(560 * scale), area.Height));

    public static Box First(Box area, double scale)
    {
        var (minW, minH) = Minimum(area, scale);
        int w = Math.Max(minW, Math.Min((int)(1500 * scale), area.Width * 9 / 10)), h = Math.Max(minH, Math.Min((int)(980 * scale), area.Height * 9 / 10));
        return new(area.X + (area.Width - w) / 2, area.Y + (area.Height - h) / 2, w, h);
    }

    /// <summary>The place of the last run. Its monitor can be gone, or its scale can be another one.</summary>
    public static Box Fit(Box r, Box area, double scale)
    {
        var (minW, minH) = Minimum(area, scale);
        int w = Math.Clamp(r.Width, minW, area.Width), h = Math.Clamp(r.Height, minH, area.Height);
        return new(Math.Clamp(r.X, area.X, area.X + area.Width - w), Math.Clamp(r.Y, area.Y, area.Y + area.Height - h), w, h);
    }
}
