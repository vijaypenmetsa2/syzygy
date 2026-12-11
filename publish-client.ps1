$ErrorActionPreference = 'Stop'

$project = Join-Path $PSScriptRoot 'src\Syzygy.Client'
# Outside OneDrive on purpose: the autostart entry points at the running exe, and a synced folder breaks that.
$out = Join-Path $env:LOCALAPPDATA 'Programs\Syzygy'

Write-Host "Quit Syzygy from its tray icon first: publishing over a running exe fails."
dotnet publish $project -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o $out
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

Write-Host "Client published to: $out"
Write-Host "Run $(Join-Path $out 'Syzygy.Client.exe'); start at login then registers that path."
