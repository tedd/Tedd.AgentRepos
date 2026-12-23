# Starts the app for an automated check of the user interface. Prints "<process id> <port>" of the browser debugging port.
# The app gets its own data folder, so the settings of the real app are not used.
# -NoWait: for a start that opens no browser, such as a second start or "-AppArgs --exit". Waits for the end of that process and prints "<process id> <exit code>".
param(
  [Parameter(Mandatory)][string]$Exe,
  [Parameter(Mandatory)][string]$Data,
  [switch]$Demo,
  [ValidateSet('auto','light','dark')][string]$Theme = 'auto',
  [string]$DemoEvent = '',
  [switch]$Toast,
  [string]$AppArgs = '',
  [switch]$NoWait
)
$ErrorActionPreference = 'Stop'
$web = Join-Path $Data 'WebView2'
$portFile = Join-Path $web 'EBWebView/DevToolsActivePort'
if (-not $NoWait -and (Test-Path $portFile)) { Remove-Item $portFile }
$env:AGENTREPOS_DATA = $Data
$env:AGENTREPOS_DEMO = if ($Demo) { '1' } else { '' }
$env:AGENTREPOS_THEME = $Theme
$env:AGENTREPOS_DEMO_EVENT = $DemoEvent
$env:AGENTREPOS_NO_TOAST = if ($Toast) { '' } else { '1' }
$env:WEBVIEW2_USER_DATA_FOLDER = $web
# Port 0: a fixed port can belong to the browser of another program, and then the script would control that program.
$env:WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS = '--remote-debugging-port=0'
$a = @{ FilePath = $Exe; PassThru = $true; WorkingDirectory = (Split-Path $Exe) }
if ($AppArgs) { $a.ArgumentList = $AppArgs }
$p = Start-Process @a
if ($NoWait) { $null = $p.Handle; $p.WaitForExit(); "$($p.Id) $($p.ExitCode)"; return }
for ($i = 0; $i -lt 600 -and -not (Test-Path $portFile) -and -not $p.HasExited; $i++) { Start-Sleep -Milliseconds 100 }
if (-not (Test-Path $portFile)) { throw "The browser did not start. Exit code: $($p.ExitCode)" }
$port = [int](Get-Content $portFile -TotalCount 1)
$owner = (Get-NetTCPConnection -LocalPort $port -State Listen).OwningProcess | Select-Object -First 1
if ((Get-CimInstance Win32_Process -Filter "ProcessId=$owner").CommandLine -notlike "*$web*") { throw "Port $port belongs to another program" }
"$($p.Id) $port"
