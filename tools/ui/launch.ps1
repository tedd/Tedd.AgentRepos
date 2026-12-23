# Starts the app for an automated check of the user interface and waits for its window. Prints the process id. Then ui.ps1 can use the window.
# The app gets its own data folder, so the settings of the real app are not used.
# -Here: on the desktop of the user. Only for a person who wants to see the window.
# -NoWait: for a start that opens no window, such as a second start or "-AppArgs --exit". Waits for the end of that process and prints "<process id> <exit code>".
param(
  [Parameter(Mandatory)][string]$Exe,
  [Parameter(Mandatory)][string]$Data,
  [switch]$Demo,
  [ValidateSet('auto','light','dark')][string]$Theme = 'auto',
  [string]$DemoEvent = '',
  [switch]$Toast,
  [string]$AppArgs = '',
  [switch]$NoWait,
  [switch]$Here
)
$ErrorActionPreference = 'Stop'
if (-not $Here) {
  # On a desktop of its own the window cannot take the keyboard focus from the user. Another name for each parallel test: $env:AGENTREPOS_TEST_DESKTOP
  $line = 'pwsh -NoProfile -File "' + $PSCommandPath + '" -Here'
  foreach ($k in $PSBoundParameters.Keys) { $v = $PSBoundParameters[$k]; $line += if ($v -is [switch]) { if ($v) { " -$k" } } else { " -$k `"$v`"" } }
  & (Join-Path $PSScriptRoot 'desk.ps1') -CommandLine $line -Desktop $(if ($env:AGENTREPOS_TEST_DESKTOP) { $env:AGENTREPOS_TEST_DESKTOP } else { 'AgentReposTest' }) -TimeoutSeconds 300
  return
}
$env:AGENTREPOS_DATA = $Data
$env:AGENTREPOS_DEMO = if ($Demo) { '1' } else { '' }
$env:AGENTREPOS_THEME = $Theme
$env:AGENTREPOS_DEMO_EVENT = $DemoEvent
$env:AGENTREPOS_NO_TOAST = if ($Toast) { '' } else { '1' }
# Start-Process gives the app no handles of this script. With the output pipe of this script in the app, desk.ps1 would wait for the end of the app.
$a = @{ FilePath = $Exe; PassThru = $true; WorkingDirectory = (Split-Path $Exe) }
if ($AppArgs) { $a.ArgumentList = $AppArgs }
$p = Start-Process @a
$null = $p.Handle
if ($NoWait) { $p.WaitForExit(); "$($p.Id) $($p.ExitCode)"; return }
for ($i = 0; $i -lt 600 -and -not $p.HasExited; $i++) { $p.Refresh(); if ($p.MainWindowHandle -ne 0) { break }; Start-Sleep -Milliseconds 100 }
if ($p.HasExited -or $p.MainWindowHandle -eq 0) { throw "The window did not open. Exit code: $($p.ExitCode)" }
"$($p.Id)"
