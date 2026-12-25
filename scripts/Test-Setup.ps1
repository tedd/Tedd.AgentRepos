# Installs the setup program, starts the app, and uninstalls it. The build on GitHub runs this before a release.
# CAUTION: the uninstall closes a running AgentRepos of the same data folder. Set AGENTREPOS_DATA to an empty folder first.
param(
  [Parameter(Mandatory)][string]$Setup,
  [Parameter(Mandatory)][string]$Version,
  [Parameter(Mandatory)][string]$Dir
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if (-not $env:AGENTREPOS_DATA) { throw 'Set AGENTREPOS_DATA first.' }
$Dir = [IO.Path]::GetFullPath($Dir)
if (Test-Path -LiteralPath $Dir) { throw "$Dir exists." }
$exe = Join-Path $Dir 'AgentRepos.exe'

function Invoke-Program([string]$File, [string[]]$Options) {
  $p = Start-Process $File -ArgumentList $Options -PassThru
  if (-not $p.WaitForExit(300000)) { $p.Kill($true); throw "$File did not end." }
  if ($p.ExitCode) { throw "$File ended with code $($p.ExitCode)." }
}

Invoke-Program (Resolve-Path $Setup) '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/SP-', "/DIR=`"$Dir`""
$found = (Get-Item -LiteralPath $exe).VersionInfo.FileVersion
if ($found -notlike "$Version*") { throw "Version $found is installed and not $Version." }
if (-not (Test-Path (Join-Path $Dir 'installed.txt'))) { throw 'installed.txt is missing, so the app would not look for updates.' }
"Installed $found"

$app = Start-Process $exe -PassThru
if ($app.WaitForExit(20000)) { throw "The app ended with code $($app.ExitCode)." }
'The app runs'

Invoke-Program (Join-Path $Dir 'unins000.exe') '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART'
if (-not $app.WaitForExit(30000)) { throw 'The uninstall did not close the app.' }
# A copy of the uninstaller in the temporary folder deletes the last files a moment later.
for ($i = 0; $i -lt 60 -and (Test-Path -LiteralPath $Dir); $i++) { Start-Sleep 1 }
$left = @(Get-ChildItem -LiteralPath $Dir -Recurse -File -ErrorAction Ignore)
if ($left) { throw "The uninstall left $($left.Count) files, for example $($left[0].FullName)." }
'Uninstalled'
