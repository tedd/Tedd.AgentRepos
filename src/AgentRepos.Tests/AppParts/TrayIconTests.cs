using AgentRepos.AppParts;

namespace AgentRepos.Tests.AppParts;

/// <summary>The icon with a real hidden window, but not with the real notification area. Messages go only to this window.</summary>
public sealed unsafe class TrayIconTests : IDisposable
{
    bool _exists, _busy;
    readonly List<uint> _calls = [];
    int _opened, _appeared, _ended;
    bool _ends;
    readonly List<string> _received = [];
    readonly TrayIcon _icon;

    public TrayIconTests() => _icon = new("AgentRepos", "none.ico", () => _opened++, [], Shell) { SessionEnds = () => _ended++, Appeared = () => _appeared++, Received = t => { if (!_ends) _received.Add(t); return !_ends; } };

    /// <summary>As Windows does it: an icon can be added only one time.</summary>
    bool Shell(uint msg, Win32.NOTIFYICONDATAW* d)
    {
        _calls.Add(msg);
        if (_busy) return false;
        bool ok = msg == 0 ? !_exists : _exists;
        if (ok && msg is 0 or 2) _exists = msg == 0;
        return ok;
    }

    nint Send(uint msg, nint w = 0, nint l = 0) => Win32.SendMessageW(_icon.Handle, msg, w, l);
    void Taskbar() => Send(Win32.RegisterWindowMessageW("TaskbarCreated"));
    void Tray(int ev) => Send(0x8001, 0, ev);

    [Fact]
    public void TheIconSurvivesAChangeOfTheScale()
    {
        Taskbar(); // the icon still exists
        Assert.True(_icon.Added && _exists);
        _exists = false; // Explorer started again
        Taskbar();
        Assert.True(_icon.Added && _exists);
    }

    [Fact]
    public void ABusyExplorerGetsTheIconLater()
    {
        _busy = true;
        _icon.SetTip("AgentRepos: 1 item at risk");
        Assert.False(_icon.Added);
        _busy = false;
        Send(0x0113, 1); // the timer
        Assert.True(_icon.Added && _exists);
        Assert.Equal(1, _appeared);
    }

    [Fact]
    public void ANewTextKeepsTheIcon()
    {
        _calls.Clear();
        _icon.SetTip("AgentRepos: 1 item at risk");
        _icon.SetTip("AgentRepos: 1 item at risk");
        Assert.Equal([1u], _calls);
    }

    [Theory, InlineData(""), InlineData("--hide"), InlineData("--route=repo/r1?item=branch%3Aæøå日本")]
    public void ASecondStartReachesTheApp(string text)
    {
        Assert.True(TrayIcon.Send(Environment.ProcessId, text));
        Assert.Equal([text], _received);
        _ends = true;
        Assert.False(TrayIcon.Send(Environment.ProcessId, text)); // then the second start waits for the end
        Assert.False(TrayIcon.Send(0, text)); // no window
    }

    [Fact]
    public void TheEndOfTheSessionIsReported()
    {
        Assert.Equal(1, Send(0x0011)); // WM_QUERYENDSESSION: the app does not stop a shutdown
        Send(0x0016, 0);
        Assert.Equal(0, _ended); // another program stopped it
        Send(0x0016, 1);
        Assert.Equal(1, _ended);
    }

    [Fact]
    public void AForeignMessageIsNotRead()
    {
        var d = new Win32.COPYDATASTRUCT { dwData = 1, cbData = 1000, lpData = 0 };
        Assert.Equal(0, Send(0x004A, 0, (nint)(&d)));
        Assert.Equal(0, Send(0x004A));
        Assert.Empty(_received);
    }

    [Theory, InlineData(0x400), InlineData(0x401)]
    public void MouseAndKeyboardOpenTheWindow(int ev) { Tray(ev); Assert.Equal(1, _opened); }

    public void Dispose() => _icon.Dispose();
}
