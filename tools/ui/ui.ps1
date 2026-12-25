# Drives the window of the app with UI Automation and takes pictures. It moves no mouse and sends no keys, so the user can go on with their work.
# Steps come as JSON from a file. Each step has one action; "id" is an AutomationId, "name" is a text that the element contains:
#   {"close":true} {"wait":500} {"shot":"file.png"} {"size":[1500,980]} {"click":{"id":"nav-todo"}} {"click":{"name":"Settings","type":"Button","nth":0}}
#   {"set":{"id":"search"},"value":"text"} {"pick":{"id":"repo"},"value":"Tedd.TUI"} {"find":{"name":"files"}} {"text":{"id":"foot"}} {"tree":{"id":"page"},"depth":6} {"scroll":{"id":"list"},"to":50}
# -Here: for a window on the desktop of the user.
param([Parameter(Mandatory)][int]$ProcId, [Parameter(Mandatory)][string]$Steps, [switch]$Here)
$ErrorActionPreference = 'Stop'
if (-not $Here) {
  # On a desktop of its own the window cannot take the keyboard focus from the user. Another name for each parallel test: $env:AGENTREPOS_TEST_DESKTOP
  $line = 'pwsh -NoProfile -File "' + $PSCommandPath + '" -Here'
  foreach ($k in $PSBoundParameters.Keys) { $v = $PSBoundParameters[$k]; $line += if ($v -is [switch]) { if ($v) { " -$k" } } else { " -$k `"$v`"" } }
  & (Join-Path $PSScriptRoot 'desk.ps1') -CommandLine $line -Desktop $(if ($env:AGENTREPOS_TEST_DESKTOP) { $env:AGENTREPOS_TEST_DESKTOP } else { 'AgentReposTest' }) -TimeoutSeconds 300
  return
}
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing
Add-Type @'
using System; using System.Text; using System.Runtime.InteropServices;
public static class Win {
  public delegate bool EP(IntPtr h, IntPtr l);
  [DllImport("user32.dll")] static extern bool EnumWindows(EP f, IntPtr l);
  [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint p);
  [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
  [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr dc, uint f);
  [DllImport("user32.dll")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr c);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr a, int x, int y, int w, int t, uint f);
  public struct RECT { public int L,T,R,B; }
  public static IntPtr Main(uint pid) { var found = IntPtr.Zero; EnumWindows((h,l)=>{ uint p; GetWindowThreadProcessId(h,out p); if(p==pid){ var c=new StringBuilder(200); GetClassName(h,c,200); if(c.ToString()=="WinUIDesktopWin32WindowClass"){ found=h; return false; } } return true; },IntPtr.Zero); return found; }
}
'@
[void][Win]::SetThreadDpiAwarenessContext([IntPtr]-4)
$h = [Win]::Main([uint32]$ProcId)
if ($h -eq [IntPtr]::Zero) { throw "Process $ProcId has no window" }
$AE = [System.Windows.Automation.AutomationElement]; $all = [System.Windows.Automation.Condition]::TrueCondition
$root = $AE::FromHandle($h)
function Find($q) {
  $c = [System.Collections.Generic.List[System.Windows.Automation.Condition]]::new()
  if ($q.id) { $c.Add([System.Windows.Automation.PropertyCondition]::new($AE::AutomationIdProperty, [string]$q.id)) }
  if ($q.type) { $c.Add([System.Windows.Automation.PropertyCondition]::new($AE::ControlTypeProperty, [System.Windows.Automation.ControlType]::($q.type))) }
  $cond = if ($c.Count -eq 0) { $all } elseif ($c.Count -eq 1) { $c[0] } else { [System.Windows.Automation.AndCondition]::new($c.ToArray()) }
  $from = if ($q.in) { Find $q.in } else { $root }
  if ($null -eq $from) { return $null }
  $hits = @($from.FindAll('Descendants', $cond) | Where-Object { -not $q.name -or "$($_.Current.Name)".Contains([string]$q.name) })
  $nth = if ($q.nth) { $q.nth } else { 0 }
  if ($hits.Count -gt $nth) { $hits[$nth] } else { $null }
}
function Need($q) { for ($i = 0; $i -lt 20; $i++) { $e = Find $q; if ($e) { return $e }; Start-Sleep -Milliseconds 150 }; throw "Not found: $($q | ConvertTo-Json -Compress)" }
function Pattern($e, $p) { $o = $null; if ($e.TryGetCurrentPattern($p::Pattern, [ref]$o)) { $o } }
function Press($e) {
  # The text or picture inside of a row or button has no action, so go up to the element that has one.
  for ($x = $e; $x; $x = [System.Windows.Automation.TreeWalker]::ControlViewWalker.GetParent($x)) {
    if ($p = Pattern $x ([System.Windows.Automation.InvokePattern])) { $p.Invoke(); return 'invoke' }
    if ($p = Pattern $x ([System.Windows.Automation.TogglePattern])) { $p.Toggle(); return 'toggle ' + $p.Current.ToggleState }
    if ($p = Pattern $x ([System.Windows.Automation.SelectionItemPattern])) { $p.Select(); return 'select' }
    if ($p = Pattern $x ([System.Windows.Automation.ExpandCollapsePattern])) { if ($p.Current.ExpandCollapseState -eq 'Expanded') { $p.Collapse() } else { $p.Expand() }; return 'expand' }
  }
  throw 'No action on this element'
}
function Show($e) {
  $c = $e.Current; $r = $c.BoundingRectangle; $box = if ($r.IsEmpty) { '-' } else { "$([int]$r.X),$([int]$r.Y) $([int]$r.Width)x$([int]$r.Height)" }
  "$($c.ControlType.ProgrammaticName -replace 'ControlType\.') '$($c.Name -replace "`n", ' ¦ ')' id=$($c.AutomationId) [$box]$(if (-not $c.IsEnabled) { ' disabled' })$(if ($c.IsOffscreen) { ' offscreen' })" }
function Tree($e, $depth, $pad = '') { "$pad$(Show $e)"; if ($depth -gt 0) { foreach ($k in $e.FindAll('Children', $all)) { Tree $k ($depth - 1) "$pad  " } } }
foreach ($s in (Get-Content -Raw $Steps | ConvertFrom-Json)) {
  try {
    if ($s.wait) { Start-Sleep -Milliseconds $s.wait }
    elseif ($s.window) { (Pattern $root ([System.Windows.Automation.WindowPattern])).SetWindowVisualState([System.Windows.Automation.WindowVisualState]::($s.window)); Start-Sleep -Milliseconds 1200; "window $($s.window)" }
    elseif ($s.close) { (Pattern $root ([System.Windows.Automation.WindowPattern])).Close(); 'close' }
    elseif ($s.size) { $k = [Win]::GetDpiForWindow($h) / 96; [void][Win]::SetWindowPos($h, 0, 0, 0, [int]($s.size[0] * $k), [int]($s.size[1] * $k), 0x416); Start-Sleep -Milliseconds 400 # 0x400: else the window makes itself smaller than the display
      $r = New-Object Win+RECT; [void][Win]::GetWindowRect($h, [ref]$r); $got = @([int](($r.R - $r.L) / $k), [int](($r.B - $r.T) / $k)); if ([Math]::Abs($got[0] - $s.size[0]) + [Math]::Abs($got[1] - $s.size[1]) -gt 4) { "The size is $($got -join 'x')" } }
    elseif ($s.click) { "click $($s.click | ConvertTo-Json -Compress): $(Press (Need $s.click))"; Start-Sleep -Milliseconds 250 }
    elseif ($s.set) { $e = Need $s.set; if (-not ($p = Pattern $e ([System.Windows.Automation.ValuePattern]))) { throw 'The element has no value' }; $p.SetValue([string]$s.value); Start-Sleep -Milliseconds 300 }
    elseif ($s.pick) { $e = Need $s.pick; (Pattern $e ([System.Windows.Automation.ExpandCollapsePattern])).Expand(); Start-Sleep -Milliseconds 400; [void](Press (Need @{ name = $s.value; type = 'ListItem' })); Start-Sleep -Milliseconds 300 }
    elseif ($s.find) { $e = Find $s.find; if ($e) { Show $e } else { "none: $($s.find | ConvertTo-Json -Compress)" } }
    elseif ($s.text) { $e = Need $s.text; ($e.FindAll('Subtree', $all) | Where-Object { $_.Current.ControlType -eq [System.Windows.Automation.ControlType]::Text } | ForEach-Object { $_.Current.Name }) -join ' | ' }
    elseif ($s.tree) { Tree (Need $s.tree) $(if ($s.depth) { $s.depth } else { 5 }) }
    elseif ($s.scroll) { $p = Pattern (Need $s.scroll) ([System.Windows.Automation.ScrollPattern]); $p.SetScrollPercent(-1, $s.to); Start-Sleep -Milliseconds 400 }
    elseif ($s.shot) {
      $r = New-Object Win+RECT; [void][Win]::GetWindowRect($h, [ref]$r)
      $b = New-Object System.Drawing.Bitmap ($r.R - $r.L), ($r.B - $r.T); $g = [System.Drawing.Graphics]::FromImage($b); $dc = $g.GetHdc()
      [void][Win]::PrintWindow($h, $dc, 2); $g.ReleaseHdc($dc); $b.Save($s.shot)
      $black = -not (1..200 | Where-Object { $p = $b.GetPixel(($_ * 7919) % $b.Width, ($_ * 104729) % $b.Height); $p.R + $p.G + $p.B -gt 0 })
      $g.Dispose(); $b.Dispose(); "shot $($s.shot)$(if ($black) { ', BLACK: Windows draws nothing while the computer is locked or disconnected' })"
    }
    else { throw 'Unknown step' }
  } catch { "ERROR $($s | ConvertTo-Json -Compress): $($_.Exception.Message)" }
}
