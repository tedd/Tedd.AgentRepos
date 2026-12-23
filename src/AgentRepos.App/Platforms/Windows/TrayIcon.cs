using System.Runtime.InteropServices;

namespace AgentRepos.AppParts;

/// <summary>Icon in the notification area. Create and dispose it on the UI thread: its hidden window needs that message loop.</summary>
sealed unsafe class TrayIcon : IDisposable
{
    const uint WM_TRAY = 0x8001, WM_LBUTTONUP = 0x0202, WM_CONTEXTMENU = 0x007B, WM_TIMER = 0x0113, WM_COPYDATA = 0x004A, WM_ENDSESSION = 0x0016, NIN_SELECT = 0x0400, NIN_KEYSELECT = 0x0401;
    const uint NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2, NIM_SETVERSION = 4;
    const nuint StartText = 0x41525354; // marks the messages of a second start
    static string ClassOf(int processId) => "AgentReposTray" + processId;
    readonly Win32.WndProc _proc;            // keep alive: native code holds the pointer
    readonly nint _hwnd, _icon;
    string _tip;
    readonly Action _open;
    readonly (string Text, Action Run)[] _menu;
    readonly uint _taskbarCreated;
    public bool Added { get; private set; }
    public int LastError { get; private set; }
    public nint Handle => _hwnd;
    /// <summary>Shell_NotifyIcon. Tests use another one.</summary>
    public delegate bool Shell(uint msg, Win32.NOTIFYICONDATAW* d);
    readonly Shell _shell;
    /// <summary>The icon was added, now or after some attempts.</summary>
    public Action? Appeared { get; init; }
    /// <summary>The text of a second start. False when the app ends and does not take it.</summary>
    public Func<string, bool>? Received { get; init; }
    /// <summary>The user logs off or Windows shuts down. The process can end as soon as this returns.</summary>
    public Action? SessionEnds { get; init; }

    public TrayIcon(string tip, string icoPath, Action open, (string, Action)[] menu, Shell? shell = null)
    {
        _tip = tip; _open = open; _menu = menu; _proc = WndProc; _shell = shell ?? Win32.Shell_NotifyIconW;
        var hinst = Win32.GetModuleHandleW(null);
        var cls = ClassOf(Environment.ProcessId);
        fixed (char* pc = cls)
        {
            var wc = new Win32.WNDCLASSEXW { cbSize = (uint)sizeof(Win32.WNDCLASSEXW), lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_proc), hInstance = hinst, lpszClassName = pc };
            if (Win32.RegisterClassExW(&wc) == 0) LastError = Marshal.GetLastPInvokeError();
        }
        // Hidden top-level window, NOT HWND_MESSAGE: message-only windows never get the TaskbarCreated broadcast.
        _hwnd = Win32.CreateWindowExW(0, cls, tip, 0, 0, 0, 0, 0, 0, 0, hinst, 0);
        Win32.ChangeWindowMessageFilterEx(_hwnd, WM_COPYDATA, 1, 0); // a normal start can also reach an app that runs as administrator
        _icon = Win32.LoadImageW(0, icoPath, 1, Win32.GetSystemMetrics(49), Win32.GetSystemMetrics(50), 0x10);
        _taskbarCreated = Win32.RegisterWindowMessageW("TaskbarCreated");
        Add();
    }

    Win32.NOTIFYICONDATAW Data()
    {
        var d = new Win32.NOTIFYICONDATAW { cbSize = (uint)sizeof(Win32.NOTIFYICONDATAW), hWnd = _hwnd, uID = 1, uFlags = 1 | 2 | 4 | 0x80, uCallbackMessage = WM_TRAY, hIcon = _icon, uVersion = 4 };
        _tip.AsSpan(0, Math.Min(_tip.Length, 127)).CopyTo(new Span<char>(d.szTip, 128));
        return d;
    }

    public void SetTip(string tip)
    {
        if (tip == _tip) return;
        _tip = tip;
        var d = Data();
        if (Added && !_shell(NIM_MODIFY, &d)) Add();
    }

    void Add()
    {
        var d = Data();
        // The icon can exist: Windows sends TaskbarCreated also after a change of the display scale. Then NIM_ADD fails.
        _shell(NIM_DELETE, &d);
        Added = _shell(NIM_ADD, &d);
        // Explorer can be too busy, for example while Windows starts.
        if (!Added) { LastError = Marshal.GetLastPInvokeError(); Win32.SetTimer(_hwnd, 1, 5000, 0); return; }
        Win32.KillTimer(_hwnd, 1);
        _shell(NIM_SETVERSION, &d);
        Appeared?.Invoke();
    }

    nint WndProc(nint h, uint msg, nint w, nint l)
    {
        if (msg == _taskbarCreated || msg == WM_TIMER) { Add(); return 0; }
        if (msg == WM_TRAY)
        {
            var ev = (uint)(l & 0xFFFF);
            if (ev is NIN_SELECT or NIN_KEYSELECT) _open();
            else if (ev == WM_CONTEXTMENU) ShowMenu();
            return 0;
        }
        if (msg == WM_ENDSESSION) { if (w != 0) SessionEnds?.Invoke(); return 0; } // 0: another program stopped the shutdown
        if (msg == WM_COPYDATA)
        {
            var d = (Win32.COPYDATASTRUCT*)l;
            return d is not null && d->dwData == StartText && d->cbData <= 1 << 15 && Received?.Invoke(new string((char*)d->lpData, 0, (int)d->cbData / 2)) == true ? 1 : 0;
        }
        return Win32.DefWindowProcW(h, msg, w, l);
    }

    /// <summary>Sends the text of a second start to the running app and lets it come to the front. False when it has no window now or did not take the text.</summary>
    public static bool Send(int processId, string text)
    {
        var h = Win32.FindWindowW(ClassOf(processId), null);
        if (h == 0) return false;
        Win32.AllowSetForegroundWindow((uint)processId);
        fixed (char* p = text)
        {
            var d = new Win32.COPYDATASTRUCT { dwData = StartText, cbData = (uint)text.Length * 2, lpData = (nint)p };
            return Win32.SendMessageTimeoutW(h, WM_COPYDATA, 0, (nint)(&d), 2 /* SMTO_ABORTIFHUNG */, 5000, out var taken) != 0 && taken == 1;
        }
    }

    void ShowMenu()
    {
        var m = Win32.CreatePopupMenu();
        for (var i = 0; i < _menu.Length; i++) Win32.AppendMenuW(m, 0, (nuint)(i + 1), _menu[i].Text);
        Win32.GetCursorPos(out var pt);
        Win32.SetForegroundWindow(_hwnd); // or the menu does not close on click-away
        var cmd = Win32.TrackPopupMenuEx(m, 0x100 | 0x2, pt.X, pt.Y, _hwnd, 0);
        Win32.DestroyMenu(m);
        if (cmd > 0) _menu[cmd - 1].Run();
    }

    public void Dispose()
    {
        var d = Data();
        _shell(NIM_DELETE, &d);
        Win32.DestroyWindow(_hwnd);
        Win32.UnregisterClassW(ClassOf(Environment.ProcessId), Win32.GetModuleHandleW(null));
        Win32.DestroyIcon(_icon);
    }
}