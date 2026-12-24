namespace AgentRepos.App;

/// <summary>
/// The colours, light and dark side by side. XAML uses them with DynamicResource, so a change of the theme changes the open window.
/// Agent colours are the first three slots of a palette that is checked for colour blindness, plus a neutral one. A colour never stands alone: a picture or a word is always beside it.
/// Contrast: text at least 4.5 to 1 on every background, also Ink3 on Hover and Selected; white glyphs on the agent colours at least 3 to 1.
/// </summary>
static class Palette
{
    static readonly (string Name, string Light, string Dark)[] Colours =
    [
        ("Page", "#F6F6F7", "#101011"), ("Surface", "#FFFFFF", "#191919"), ("Raised", "#FFFFFF", "#222223"), ("Hover", "#F0F1F4", "#242427"), ("Selected", "#E6EFFB", "#1B2B40"),
        ("Line", "#E4E4E7", "#2D2D30"), ("LineStrong", "#C8C8CE", "#48484D"), ("Ink", "#191919", "#EFEFEF"), ("Ink2", "#5C5C62", "#A5A5AB"), ("Ink3", "#68686F", "#95959C"),
        ("Accent", "#1B64BE", "#6AABF1"), ("Critical", "#B3261E", "#FF8A80"), ("CriticalBg", "#FDECEA", "#3A1B1A"), ("Warning", "#8A5300", "#F5B94A"), ("WarningBg", "#FFF4DC", "#35280F"),
        ("Good", "#006C10", "#53C556"), ("GoodBg", "#E6F5E8", "#14301A"), ("InfoBg", "#ECEEF2", "#2A2B2F"), ("Mark", "#FFE08A", "#6B5200"), ("Dim", "#66000000", "#99000000"),
        ("Meter", "#257DE0", "#338CED"), ("MeterLow", "#DC3C3D", "#EC5A5B"), ("MeterTrack", "#DFE7F1", "#2B3542"),
        (AgentIds.Claude, "#E76624", "#E76624"), (AgentIds.Codex, "#00A085", "#00A888"), (AgentIds.Antigravity, "#257DE0", "#338CED"), (AgentIds.Cursor, "#33343A", "#D8D8DC"),
        ("other", "#77777F", "#8B8B92"), ("Glyph", "#FFFFFF", "#FFFFFF"), ("GlyphOfCursor", "#FFFFFF", "#191919"), ("None", "#00FFFFFF", "#00FFFFFF")
    ];

    static readonly ResourceDictionary Light = Make(c => Color.FromArgb(c.Light)), Dark = Make(c => Color.FromArgb(c.Dark));
    static ResourceDictionary? _now;

    static ResourceDictionary Make(Func<(string Name, string Light, string Dark), Color> of)
    {
        var d = new ResourceDictionary();
        foreach (var c in Colours) d[c.Name] = of(c);
        return d;
    }

    /// <summary>A contrast theme of Windows is on. Then the app uses its colours, as the controls of Windows do.</summary>
    public static bool Contrast { get; set; }

    /// <summary>Text and lines get the text colour of the contrast theme. Only the agents keep their colours, with a white picture on them.</summary>
    static ResourceDictionary OfWindows()
    {
        var settings = new Windows.UI.ViewManagement.UISettings();
        Color Of(Windows.UI.ViewManagement.UIElementType t) => settings.UIElementColor(t) is var c ? Color.FromRgb(c.R, c.G, c.B) : Colors.Transparent;
        var (back, text, chosen, link) = (Of(Windows.UI.ViewManagement.UIElementType.Window), Of(Windows.UI.ViewManagement.UIElementType.WindowText), Of(Windows.UI.ViewManagement.UIElementType.Highlight), Of(Windows.UI.ViewManagement.UIElementType.Hotlight));
        // The text on it keeps its colour, so it can only have a part of the colour for selected things.
        var tint = Color.FromRgb(back.Red + (chosen.Red - back.Red) * 0.3f, back.Green + (chosen.Green - back.Green) * 0.3f, back.Blue + (chosen.Blue - back.Blue) * 0.3f);
        bool dark = back.GetLuminosity() < 0.5;
        return Make(c => c.Name switch
        {
            "Page" or "Surface" or "Raised" or "CriticalBg" or "WarningBg" or "GoodBg" or "InfoBg" => back,
            "Hover" or "Selected" or "Mark" or "MeterTrack" => tint,
            "Accent" => link,
            "Meter" => chosen,
            "Line" or "LineStrong" or "Ink" or "Ink2" or "Ink3" or "Critical" or "Warning" or "Good" or "MeterLow" => text,
            _ => Color.FromArgb(dark ? c.Dark : c.Light)
        });
    }

    /// <summary>Puts the colours of the current theme into the app. Only one dictionary changes, so each element looks once.</summary>
    public static void Use(Application app)
    {
        var next = Contrast ? OfWindows() : app.RequestedTheme == AppTheme.Dark ? Dark : Light;
        if (next == _now) return;
        var all = app.Resources.MergedDictionaries;
        all.Add(next);
        if (_now is not null) all.Remove(_now);
        _now = next;
    }

    public static string OfAgent(string agent) => AgentIds.Trackable.Contains(agent) ? agent : "other";
}
