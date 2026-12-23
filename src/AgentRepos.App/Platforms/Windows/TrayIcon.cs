using System.Runtime.InteropServices;

namespace AgentRepos.App.WinUI;

/// <summary>Icon in the notification area. Create and dispose it on the UI thread: its hidden window needs that message loop.</summary>
sealed unsafe class TrayIcon : IDisposable
{
    const uint WM_TRAY = 0x8001, WM_LBUTTONUP = 0x0202, WM_CONTEXTMENU = 0x007B, NIN_SELECT = 0x0400;
    readonly Win32.WndProc _proc;            // keep alive: native code holds the pointer
    readonly nint _hwnd, _icon;
    string _tip;
    readonly Action _open;
    readonly (string Text, Action Run)[] _menu;
    readonly uint _taskbarCreated;
    public bool Added { get; private set; }
    public int LastError { get; private set; }

    public TrayIcon(string tip, string icoPath, Action open, (string, Action)[] menu)
    {
        _tip = tip; _open = open; _menu = menu; _proc = WndProc;
        var hinst = Win32.GetModuleHandleW(null);
        var cls = "AgentReposTray" + Environment.ProcessId;
        fixed (char* pc = cls)
        {
            var wc = new Win32.WNDCLASSEXW { cbSize = (uint)sizeof(Win32.WNDCLASSEXW), lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_proc), hInstance = hinst, lpszClassName = pc };
            if (Win32.RegisterClassExW(&wc) == 0) LastError = Marshal.GetLastPInvokeError();
        }
        // Hidden top-level window, NOT HWND_MESSAGE: message-only windows never get the TaskbarCreated broadcast.
        _hwnd = Win32.CreateWindowExW(0, cls, tip, 0, 0, 0, 0, 0, 0, 0, hinst, 0);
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
        if (Added) Win32.Shell_NotifyIconW(1, &d); // NIM_MODIFY
    }

    void Add()
    {
        var d = Data();
        Added = Win32.Shell_NotifyIconW(0, &d);
        if (!Added) { LastError = Marshal.GetLastPInvokeError(); return; }
        Win32.Shell_NotifyIconW(4, &d); // NIM_SETVERSION 4
    }

    nint WndProc(nint h, uint msg, nint w, nint l)
    {
        if (msg == _taskbarCreated) { Add(); return 0; }
        if (msg == WM_TRAY)
        {
            var ev = (uint)(l & 0xFFFF);
            if (ev is NIN_SELECT) _open();
            else if (ev == WM_CONTEXTMENU) ShowMenu();
            return 0;
        }
        return Win32.DefWindowProcW(h, msg, w, l);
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
        Win32.Shell_NotifyIconW(2, &d);
        Win32.DestroyWindow(_hwnd);
        Win32.DestroyIcon(_icon);
    }
}