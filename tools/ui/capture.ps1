# Saves a picture of the whole window with its title bar, also when it is behind other windows. -Info lists the windows of the process.
param([int]$ProcId,[string]$Out,[switch]$Info)
Add-Type -AssemblyName System.Drawing
Add-Type @'
using System; using System.Text; using System.Collections.Generic; using System.Runtime.InteropServices;
public static class W {
  public delegate bool EP(IntPtr h, IntPtr l);
  [DllImport("user32.dll")] public static extern bool EnumWindows(EP f, IntPtr l);
  [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint p);
  [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll",CharSet=CharSet.Unicode)] public static extern int GetClassName(IntPtr h, StringBuilder s, int n);
  [DllImport("user32.dll",CharSet=CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
  [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr dc, uint f);
  [DllImport("user32.dll")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr c);
  [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr h, int a, out RECT r, int s);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
  public struct RECT { public int L,T,R,B; }
  public static List<string> List(uint pid){ var o=new List<string>(); EnumWindows((h,l)=>{ uint p; GetWindowThreadProcessId(h,out p); if(p==pid){ var c=new StringBuilder(200); GetClassName(h,c,200); var t=new StringBuilder(200); GetWindowText(h,t,200); o.Add(h.ToInt64()+"|"+IsWindowVisible(h)+"|"+c+"|"+t);} return true;},IntPtr.Zero); return o; }
}
'@
[void][W]::SetThreadDpiAwarenessContext([IntPtr]-4)
$list = [W]::List([uint32]$ProcId)
if ($Info) { $list; return }
$h = [IntPtr][long](($list | Where-Object { $_ -match '\|WinUIDesktopWin32WindowClass\|' } | Select-Object -First 1) -split '\|')[0]
$r = New-Object W+RECT; [void][W]::GetWindowRect($h,[ref]$r)
$bmp = New-Object System.Drawing.Bitmap ($r.R-$r.L),($r.B-$r.T)
$g = [System.Drawing.Graphics]::FromImage($bmp); $dc = $g.GetHdc()
$ok = [W]::PrintWindow($h,$dc,2)   # PW_RENDERFULLCONTENT
$g.ReleaseHdc($dc); $bmp.Save($Out); "printwindow=$ok hwnd=$h rect=$($r.L),$($r.T),$($r.R),$($r.B)"