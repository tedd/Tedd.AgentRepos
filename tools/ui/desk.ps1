# Runs a program on a desktop of its own (CreateDesktop), so that the windows of a test never take the keyboard focus or the screen of the user.
# Without -NoWait it waits for the end and prints the output of the program, else it prints the process id. The desktop goes away with its last program.
param([Parameter(Mandatory)][string]$CommandLine, [string]$Desktop = 'AgentReposTest', [string]$Folder = (Get-Location).Path, [switch]$NoWait, [int]$TimeoutSeconds = 150)
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
Add-Type @'
using System; using System.ComponentModel; using System.IO; using System.Runtime.InteropServices; using System.Text; using Microsoft.Win32.SafeHandles;
public static class Desk {
  [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] struct SI { public int cb; public string r; public string desktop; public string title; public int x,y,w,h,cx,cy,fill,flags; public short show,cb2; public IntPtr r2,i,o,e; }
  [StructLayout(LayoutKind.Sequential)] struct PI { public IntPtr p,t; public int pid,tid; }
  [StructLayout(LayoutKind.Sequential)] struct SA { public int n; public IntPtr d; public int inherit; }
  [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr CreateDesktopW(string n, IntPtr a, IntPtr b, int f, uint access, ref SA s);
  [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string text, uint revision, out IntPtr descriptor, IntPtr size);
  [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool CreateProcessW(string app, StringBuilder cmd, IntPtr pa, IntPtr ta, bool inherit, uint flags, IntPtr env, string dir, ref SI si, out PI pi);
  [DllImport("kernel32.dll", SetLastError = true)] static extern bool CreatePipe(out IntPtr r, out IntPtr w, ref SA a, int size);
  [DllImport("kernel32.dll")] static extern bool SetHandleInformation(IntPtr h, int mask, int flags);
  [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
  [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(IntPtr h, uint ms);
  [DllImport("kernel32.dll")] static extern bool TerminateProcess(IntPtr h, uint code);
  public static string Run(string desktop, string cmd, string dir, bool wait, int timeout) {
    // Like the desktop of the user, it has the mark "low". Else the git process with low integrity, which tests the merges, waits for its console without an end.
    var own = new SA(); own.n = Marshal.SizeOf<SA>();
    var sid = System.Security.Principal.WindowsIdentity.GetCurrent().User;
    if (!ConvertStringSecurityDescriptorToSecurityDescriptorW("D:(A;;GA;;;" + sid + ")(A;;GA;;;SY)S:(ML;;NW;;;LW)", 1, out own.d, IntPtr.Zero)) throw new Win32Exception();
    if (CreateDesktopW(desktop, IntPtr.Zero, IntPtr.Zero, 0, 0x10000000, ref own) == IntPtr.Zero) throw new Win32Exception(); // stays open until this process ends
    var si = new SI { desktop = "WinSta0\\" + desktop }; si.cb = Marshal.SizeOf<SI>();
    IntPtr r = IntPtr.Zero, w = IntPtr.Zero;
    if (wait) { var sa = new SA { inherit = 1 }; sa.n = Marshal.SizeOf<SA>(); CreatePipe(out r, out w, ref sa, 0); SetHandleInformation(r, 1, 0); si.flags = 0x100; si.o = si.e = w; }
    PI pi;
    if (!CreateProcessW(null, new StringBuilder(cmd), IntPtr.Zero, IntPtr.Zero, wait, 0x08000000, IntPtr.Zero, dir, ref si, out pi)) throw new Win32Exception(); // no console window
    if (!wait) { WaitForSingleObject(pi.p, 0); CloseHandle(pi.t); return pi.pid.ToString(); }
    CloseHandle(w);
    var read = System.Threading.Tasks.Task.Run(() => { using (var s = new StreamReader(new FileStream(new SafeFileHandle(r, true), FileAccess.Read), Encoding.UTF8)) return s.ReadToEnd(); });
    if (WaitForSingleObject(pi.p, (uint)timeout * 1000) != 0) TerminateProcess(pi.p, 1);
    return read.Result.TrimEnd();
  }
}
'@
[Desk]::Run($Desktop, $CommandLine, $Folder, -not $NoWait, $TimeoutSeconds)
