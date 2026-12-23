namespace AgentRepos.App;

/// <summary>The page that is open, and the pages before it. Only for the thread of the window.</summary>
static class Nav
{
    const int MaxBack = 50;
    static readonly List<Route> Before = [];

    public static Route Current { get; private set; } = Route.Home;
    public static bool CanGoBack => Before.Count > 0;
    /// <summary>Another page must open, or the same page with another address.</summary>
    public static event Action? Changed;

    public static void Go(string route)
    {
        var next = new Route(route);
        if (next.Text != Current.Text)
        {
            Before.Add(Current);
            if (Before.Count > MaxBack) Before.RemoveAt(0);
        }
        Current = next;
        Changed?.Invoke();
    }

    /// <summary>The open page writes its filter into the address. "Back" then finds the same filter again. No page opens.</summary>
    public static void Replace(Route route) => Current = route;

    public static void Back()
    {
        if (Before.Count == 0) return;
        Current = Before[^1];
        Before.RemoveAt(Before.Count - 1);
        Changed?.Invoke();
    }
}
