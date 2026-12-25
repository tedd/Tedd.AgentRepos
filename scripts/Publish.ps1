# Builds the setup program: artifacts/dist/AgentRepos-Setup-win-x64.exe and its .sha256 file.
# The app in it brings .NET and the Windows App Runtime, so the user needs to install nothing else but git.
param(
  [ValidatePattern('^\d+\.\d+\.\d+$')][string]$Version = '0.1.0',
  # Everything is written below this folder.
  [string]$Out = (Join-Path $PSScriptRoot '../artifacts')
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$Out = [IO.Path]::GetFullPath($Out)
$payload = Join-Path $Out 'payload'; $dist = Join-Path $Out 'dist'; $tools = Join-Path $Out 'tools'
foreach ($d in $payload, $dist) { if (Test-Path -LiteralPath $d) { Remove-Item -LiteralPath $d -Recurse -Force } }
New-Item -ItemType Directory -Force -Path $payload, $dist, $tools | Out-Null

# ---------- app ----------
dotnet publish (Join-Path $repo 'src/AgentRepos.App/AgentRepos.App.csproj') -c Release --artifacts-path (Join-Path $Out 'build') -o $payload "-p:Version=$Version" `
  -p:SelfContained=true -p:WindowsAppSDKSelfContained=true -p:PublishReadyToRun=true -p:DebugType=None -p:DebugSymbols=false
if ($LASTEXITCODE) { throw 'The build of the app failed.' }
Get-ChildItem -LiteralPath $payload -Recurse -File -Filter *.pdb | Remove-Item
foreach ($f in 'AgentRepos.exe', 'appicon.ico', 'coreclr.dll', 'Microsoft.ui.xaml.dll') { if (-not (Test-Path (Join-Path $payload $f))) { throw "The app has no $f." } }
$built = (Get-Item (Join-Path $payload 'AgentRepos.exe')).VersionInfo.FileVersion
if ($built -notlike "$Version*") { throw "The app has version $built and not $Version." }

# ---------- Inno Setup, from its NuGet package ----------
$inno = '6.7.3'; $sum = 'F780898E402FF80612CC8D9FCB8C6E02932BD1CB4C900FFDAA31F9341CFB49F4'
$iscc = Join-Path $tools "inno-$inno/tools/ISCC.exe"
if (-not (Test-Path $iscc)) {
  $zip = Join-Path $tools "inno-$inno.zip"
  Invoke-WebRequest "https://api.nuget.org/v3-flatcontainer/tools.innosetup/$inno/tools.innosetup.$inno.nupkg" -OutFile $zip
  if ((Get-FileHash $zip -Algorithm SHA256).Hash -ne $sum) { throw 'The package of Inno Setup has another checksum.' }
  Expand-Archive $zip (Join-Path $tools "inno-$inno") -Force
}

# ---------- setup program ----------
& $iscc /Qp "/DVersion=$Version" "/DPayload=$payload" "/O$dist" (Join-Path $repo 'installer/AgentRepos.iss')
if ($LASTEXITCODE) { throw 'The build of the setup program failed.' }
$setup = Join-Path $dist 'AgentRepos-Setup-win-x64.exe'
"$((Get-FileHash $setup -Algorithm SHA256).Hash.ToLowerInvariant())  $(Split-Path -Leaf $setup)" | Set-Content "$setup.sha256" -Encoding ascii
Get-ChildItem $dist | ForEach-Object { "$($_.FullName)  $([Math]::Round($_.Length / 1MB, 1)) MB" }
