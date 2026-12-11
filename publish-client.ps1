$ErrorActionPreference = 'Stop'

$project = Join-Path $PSScriptRoot 'src\Syzygy.Client'
$out = Join-Path $PSScriptRoot 'dist\client'

dotnet publish $project -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o $out
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

Write-Host "Client published: $(Join-Path $out 'Syzygy.Client.exe')"
