param([switch]$Installer)
$ErrorActionPreference = 'Stop'

$project = Join-Path $PSScriptRoot 'src\Syzygy.Client'
# Outside OneDrive on purpose: the autostart entry points at the running exe, and a synced folder breaks that.
$out = if ($Installer) { Join-Path $PSScriptRoot 'installer\publish' } else { Join-Path $env:LOCALAPPDATA 'Programs\Syzygy' }

if (-not $Installer) { Write-Host "Quit Syzygy from its tray icon first: publishing over a running exe fails." }
dotnet publish $project -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o $out
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

Write-Host "Client published to: $out"
Write-Host "Run $(Join-Path $out 'Syzygy.Client.exe'); start at login then registers that path."

if ($Installer) {
    $iscc = @('C:\Program Files (x86)\Inno Setup 6\ISCC.exe', (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe')) | Where-Object { Test-Path $_ } | Select-Object -First 1
    if (-not $iscc) { throw 'Inno Setup 6 not found; install it from https://jrsoftware.org/isinfo.php' }
    & $iscc "/DMyAppVersion=0.0.0-local" "/DPublishDir=$out" (Join-Path $PSScriptRoot 'installer\Syzygy.iss')
    if ($LASTEXITCODE -ne 0) { throw "ISCC failed with exit code $LASTEXITCODE" }
    Write-Host "Installer: $(Join-Path $PSScriptRoot 'installer\Output\SyzygySetup.exe')"
}
