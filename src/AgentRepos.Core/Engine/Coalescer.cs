namespace AgentRepos.Core.Engine;

/// <summary>Joins many requests into few runs: waits a short time after the first request, runs once, and runs again if a request came in between.</summary>
sealed class Coalescer(string name, TimeSpan delay, Func<Task> work, CancellationToken stop)
{
    readonly Lock _lock = new();
    bool _active, _again;

    public void Request()
    {
        lock (_lock)
        {
            if (_active) { _again = true; return; }
            _active = true; _again = false;
        }
        _ = Task.Run(RunAsync, CancellationToken.None);
    }

    public bool IsIdle { get { lock (_lock) return !_active; } }

    async Task RunAsync()
    {
        while (true)
        {
            try
            {
                await Task.Delay(delay, stop);
                lock (_lock) _again = false;
                await work();
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { lock (_lock) _active = false; return; }
            catch (Exception e) { AppLog.Error(name, e); }
            lock (_lock) if (!_again) { _active = false; return; }
        }
    }
}
