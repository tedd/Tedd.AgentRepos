namespace AgentRepos.App;

/// <summary>
/// Work that waits in the queue of the window thread. Windows ends the app without a message when such work throws. Here the error goes into the log and the app goes on:
/// an error of one page must not end it, because it also watches the repositories.
/// </summary>
static class Safe
{
    public static void Run(Action work)
    {
        try { work(); }
        catch (Exception e) when (Desktop.IsStarted) { AppLog.Error("window", e); }
    }

    public static void Later(this IDispatcher d, Action work) => d.Dispatch(() => Run(work));

    /// <summary>For the code after an "await".</summary>
    public sealed class Context(SynchronizationContext inner) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) => inner.Post(s => Run(() => d(s)), state);
        public override void Send(SendOrPostCallback d, object? state) => inner.Send(d, state);
        public override SynchronizationContext CreateCopy() => new Context(inner.CreateCopy());
    }
}
