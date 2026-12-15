param(
    [Parameter(Mandatory)][string]$Archive,
    [Parameter(Mandatory)][string]$Version,
    [string]$Destination = (Join-Path ([System.IO.Path]::GetTempPath()) ("engine-version-" + [guid]::NewGuid()))
)
$ErrorActionPreference = 'Stop'

if (-not (Test-Path -LiteralPath $Archive -PathType Leaf)) { throw "check-engine-version: $Archive does not exist" }
New-Item -ItemType Directory -Force -Path $Destination | Out-Null
Expand-Archive -LiteralPath $Archive -DestinationPath $Destination -Force
$binary = Get-ChildItem -Path $Destination -Recurse -File -Filter 'reelbolt-engine.exe' | Select-Object -First 1
if (-not $binary) { throw "check-engine-version: $Archive holds no reelbolt-engine.exe" }
$reported = (& $binary.FullName version | Out-String).Trim()
if ($LASTEXITCODE -ne 0) { throw "check-engine-version: version exited $LASTEXITCODE" }
if ($reported -ne $Version) { throw "check-engine-version: the engine reports version '$reported', not '$Version'" }
if ($env:GITHUB_ENV) { "ENGINE_EXE=$($binary.FullName)" | Out-File -FilePath $env:GITHUB_ENV -Append -Encoding utf8 }
Write-Output "the engine reports version $reported"
