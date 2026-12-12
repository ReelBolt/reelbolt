param(
    [string]$Release = 'b6.1.1',
    [string]$FfmpegSha256 = '8883a3dffbd0a16cf4ef95206ea05283f78908dbfb118f73c83f4951dcc06d77',
    [string]$FfprobeSha256 = 'f309e6223ad89d2fe54bccd420a7709b66fd27540674e92309578ed491a43c8d',
    [string]$Destination = (Join-Path $env:RUNNER_TEMP 'ffmpeg-static')
)
$ErrorActionPreference = 'Stop'

New-Item -ItemType Directory -Force -Path $Destination | Out-Null
$tools = @{ ffmpeg = $FfmpegSha256; ffprobe = $FfprobeSha256 }
foreach ($tool in $tools.Keys) {
    $archive = Join-Path $Destination "$tool.gz"
    $target = Join-Path $Destination "$tool.exe"
    $url = "https://github.com/eugeneware/ffmpeg-static/releases/download/$Release/$tool-win32-x64.gz"
    Invoke-WebRequest -Uri $url -OutFile $archive
    $actual = (Get-FileHash -Algorithm SHA256 -Path $archive).Hash.ToLowerInvariant()
    if ($actual -ne $tools[$tool]) {
        throw "install-ffmpeg: $tool archive hash $actual does not match the pinned $($tools[$tool])"
    }
    $source = [System.IO.File]::OpenRead($archive)
    try {
        $gzip = New-Object System.IO.Compression.GZipStream($source, [System.IO.Compression.CompressionMode]::Decompress)
        $sink = [System.IO.File]::Create($target)
        try { $gzip.CopyTo($sink) } finally { $sink.Dispose(); $gzip.Dispose() }
    } finally { $source.Dispose() }
}

$ffmpeg = Join-Path $Destination 'ffmpeg.exe'
$ffprobe = Join-Path $Destination 'ffprobe.exe'
& $ffmpeg -hide_banner -version | Select-Object -First 1
& $ffprobe -hide_banner -version | Select-Object -First 1
if ($env:GITHUB_ENV) {
    "ENGINE_FFMPEG=$ffmpeg" | Out-File -FilePath $env:GITHUB_ENV -Append -Encoding utf8
    "ENGINE_FFPROBE=$ffprobe" | Out-File -FilePath $env:GITHUB_ENV -Append -Encoding utf8
    $Destination | Out-File -FilePath $env:GITHUB_PATH -Append -Encoding utf8
}
Write-Output "install-ffmpeg: ok"
