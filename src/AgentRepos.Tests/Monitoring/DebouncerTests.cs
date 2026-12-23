using System.Collections.Concurrent;
using AgentRepos.Core.Monitoring;

namespace AgentRepos.Tests.Monitoring;

public sealed class DebouncerTests : IDisposable
{
    /// <summary>Time moves only with <see cref="Advance"/>. One tick is one millisecond.</summary>
    sealed class ManualTime : TimeProvider
    {
        sealed class T(ManualTime owner, TimerCallback callback, object? state) : ITimer
        {
            public long Due = long.MaxValue;
            public bool Change(TimeSpan due, TimeSpan period) { Due = due == Timeout.InfiniteTimeSpan ? long.MaxValue : owner._now + (long)Math.Ceiling(due.TotalMilliseconds); return true; }
            public void Fire() { Due = long.MaxValue; callback(state); }
            public void Dispose() => Due = long.MaxValue;
            public ValueTask DisposeAsync() { Dispose(); return default; }
        }
        long _now = 1000;
        readonly List<T> _timers = [];
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => _now;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan due, TimeSpan period) { var t = new T(this, callback, state); t.Change(due, period); _timers.Add(t); return t; }
        public void Advance(int ms) { for (int i = 0; i < ms; i++) { _now++; foreach (var t in _timers.ToArray()) if (t.Due <= _now) t.Fire(); } }
        public bool HasTimer => _timers.Exists(t => t.Due != long.MaxValue);
    }

    readonly ManualTime _time = new();
    readonly BlockingCollection<string> _raised = [];
    readonly Debouncer<string> _d;
    Action<string>? _handler;

    public DebouncerTests() => _d = new(_time, TimeSpan.FromMilliseconds(700), TimeSpan.FromSeconds(5), (a, b) => a + b, (key, x) => { _raised.Add(key + ":" + x); _handler?.Invoke(key); });
    public void Dispose() => _d.Dispose();

    string Take() => _raised.TryTake(out var x, 60_000) ? x : "timeout";
    void Nothing() { Assert.False(_d.IsRunning("k")); Assert.Empty(_raised); }
    void WaitIdle() => Assert.True(SpinWait.SpinUntil(() => _d.IsIdle, 60_000));

    [Fact]
    public void Raises_once_after_the_quiet_time()
    {
        _d.Post("k", "a", null, 0); _time.Advance(600); Nothing();
        _d.Post("k", "b", null, 0); _time.Advance(690); Nothing();
        _time.Advance(15);
        Assert.Equal("k:ab", Take());
        WaitIdle();
        Assert.False(_time.HasTimer);
    }

    [Fact]
    public void Raises_under_constant_change_after_the_longest_time()
    {
        for (int i = 0; i < 49; i++) { _d.Post("k", "x", null, 0); _time.Advance(100); }
        Nothing();
        _d.Post("k", "x", null, 0); _time.Advance(105);
        Assert.Equal("k:" + new string('x', 50), Take());
    }

    [Fact]
    public void Targets_do_not_delay_each_other()
    {
        _d.Post("k", "a", null, 0); _time.Advance(500);
        _d.Post("m", "b", null, 0); _time.Advance(205);
        Assert.Equal("k:a", Take());
        Nothing();
        _time.Advance(500);
        Assert.Equal("m:b", Take());
    }

    [Fact]
    public void One_target_is_never_raised_twice_at_once()
    {
        using var go = new ManualResetEventSlim();
        int inside = 0, most = 0;
        _handler = _ => { most = Math.Max(most, Interlocked.Increment(ref inside)); go.Wait(60_000); Interlocked.Decrement(ref inside); };
        _d.Post("k", "a", null, 0); _time.Advance(705);
        Assert.Equal("k:a", Take());
        _d.Post("k", "b", null, 0); _time.Advance(3000);
        _d.Post("k", "c", null, 0); _time.Advance(3000);
        Assert.Empty(_raised);
        go.Set();
        Assert.True(SpinWait.SpinUntil(() => !_d.IsRunning("k"), 60_000));
        _time.Advance(5);
        Assert.Equal("k:bc", Take());
        WaitIdle();
        Assert.Equal(1, most);
    }

    [Fact]
    public void The_oldest_position_counts_until_the_handler_returned()
    {
        using var go = new ManualResetEventSlim();
        _handler = _ => go.Wait(60_000);
        Assert.Equal(long.MaxValue, _d.OldestPending("D:\\"));
        _d.Post("k", "a", "D:\\", 100); _d.Post("k", "b", "D:\\", 200); _d.Post("m", "c", "C:\\", 50);
        Assert.Equal(100, _d.OldestPending("d:\\"));
        Assert.Equal(50, _d.OldestPending("C:\\"));
        _time.Advance(705); Take(); Take();
        _d.Post("k", "d", "D:\\", 300);
        Assert.Equal(100, _d.OldestPending("D:\\"));
        go.Set();
        Assert.True(SpinWait.SpinUntil(() => _d.OldestPending("D:\\") == 300, 60_000));
    }

    [Fact]
    public void Removed_targets_are_forgotten()
    {
        _d.Post("k", "a", "D:\\", 1); _d.Post("m", "b", "D:\\", 2);
        _d.Keep(k => k == "m");
        Assert.Equal(2, _d.OldestPending("D:\\"));
        _time.Advance(705);
        Assert.Equal("m:b", Take());
        Nothing();
    }

    [Fact]
    public void Defaults_of_the_app()
    {
        var o = new MonitorOptions();
        Assert.Equal((0.7, 5, 2, 10, 2), (o.RepoQuiet.TotalSeconds, o.RepoLongest.TotalSeconds, o.AgentQuiet.TotalSeconds, o.AgentLongest.TotalSeconds, o.PollInterval.TotalSeconds));
    }
}
