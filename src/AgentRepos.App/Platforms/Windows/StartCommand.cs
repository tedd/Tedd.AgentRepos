namespace AgentRepos.AppParts;

enum StartAction { Show, Tray, Hide, Exit }

/// <summary>What a start of the app asks for. When the app runs already, the new process sends this to it and ends.</summary>
/// <param name="Route">A page of the app, for example "todo".</param>
sealed record StartCommand(StartAction Action, string? Route = null)
{
    const string RouteArg = "--route=";
    static readonly (string Arg, StartAction Action)[] Switches = [("--exit", StartAction.Exit), ("--hide", StartAction.Hide), ("--tray", StartAction.Tray)];

    /// <summary>The start by a click on a pop-up.</summary>
    public static StartCommand Open(string? route) => new(StartAction.Show, route is null ? null : Page(route));

    /// <param name="args">Whole arguments: a route can contain the text of a switch, because branch names are in it.</param>
    public static StartCommand Parse(IReadOnlyCollection<string> args) => new(
        Switches.FirstOrDefault(s => args.Contains(s.Arg)).Action,
        args.FirstOrDefault(a => a.StartsWith(RouteArg, StringComparison.Ordinal)) is { } r ? Page(r[RouteArg.Length..]) : null);

    /// <summary>The text for the running app. <see cref="FromText"/> reads it.</summary>
    public string ToText() => string.Join('\n', [.. Switches.Where(s => s.Action == Action).Select(s => s.Arg), .. Route is null ? (string[])[] : [RouteArg + Route]]);
    public static StartCommand FromText(string text) => Parse(text.Split('\n'));

    /// <summary>Only pages of the app, no addresses.</summary>
    static string? Page(string s) => s.Trim(' ', '"').TrimStart('/') is { Length: > 0 } p && !p.Any(char.IsControl) && !Uri.TryCreate(p, UriKind.Absolute, out _) ? p : null;
}
