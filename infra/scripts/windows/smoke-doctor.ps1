param(
    [Parameter(Mandatory)][string]$Engine,
    [Parameter(Mandatory)][string]$Ffmpeg,
    [Parameter(Mandatory)][string]$Ffprobe
)
$ErrorActionPreference = 'Stop'

$output = & $Engine doctor --ffmpeg $Ffmpeg --ffprobe $Ffprobe
if ($LASTEXITCODE -ne 0) { throw "smoke-doctor: doctor exited $LASTEXITCODE`n$output" }
$report = ($output -join "`n") | ConvertFrom-Json
if (-not $report.ffmpeg.found) { throw 'smoke-doctor: ffmpeg not reported as found' }
if (-not $report.ffprobe.found) { throw 'smoke-doctor: ffprobe not reported as found' }
if (-not $report.engineVersion) { throw 'smoke-doctor: no engineVersion in the report' }
Write-Output "smoke-doctor: ok (engine $($report.engineVersion))"
