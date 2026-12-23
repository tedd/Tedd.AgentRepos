using AgentRepos.AppParts;

namespace AgentRepos.Tests.AppParts;

/// <summary>The icon with a real hidden window, but not with the real notification area. Messages go only to this window.</summary>
public sealed unsafe class TrayIconTests : IDisposable
{
    bool _exists, _busy;
    readonly List<uint> _calls = [];
    int _opened, _appeared;
    readonly TrayIcon _icon;

    public TrayIconTests() => _icon = new("AgentRepos", "none.ico", () => _opened++, [], Shell) { Appeared = () => _appeared++ };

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

    [Theory, InlineData(0x400), InlineData(0x401)]
    public void MouseAndKeyboardOpenTheWindow(int ev) { Tray(ev); Assert.Equal(1, _opened); }

    public void Dispose() => _icon.Dispose();
}
