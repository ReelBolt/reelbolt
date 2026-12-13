param(
    [Parameter(Mandatory)][string]$Engine,
    [Parameter(Mandatory)][string]$Root,
    [string]$Ffmpeg = 'ffmpeg',
    [int]$TimeoutSeconds = 120
)
$ErrorActionPreference = 'Stop'

New-Item -ItemType Directory -Force -Path $Root | Out-Null
$stdout = Join-Path $Root 'serve.out'
$stderr = Join-Path $Root 'serve.err'
$env:PATH = (Split-Path -Parent (Get-Command $Ffmpeg).Source) + [IO.Path]::PathSeparator + $env:PATH
$process = Start-Process -FilePath $Engine -ArgumentList @('serve', '--root', $Root, '--port', '0') `
    -RedirectStandardOutput $stdout -RedirectStandardError $stderr -PassThru
try {
    $handshake = $null
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while (-not $handshake -and (Get-Date) -lt $deadline) {
        if ($process.HasExited) { throw "smoke-render: engine exited $($process.ExitCode)`n$(Get-Content -Raw $stderr)" }
        $line = if (Test-Path $stdout) { Get-Content -Path $stdout -TotalCount 1 } else { $null }
        if ($line) { $handshake = $line | ConvertFrom-Json }
        else { Start-Sleep -Milliseconds 250 }
    }
    if (-not $handshake) { throw "smoke-render: no handshake within $TimeoutSeconds s" }

    $api = "$($handshake.url.TrimEnd('/'))/api/public/v1/projects"
    $headers = @{ Authorization = "Bearer $($handshake.token)" }
    function Post([string]$uri, $body) {
        Invoke-RestMethod -Method Post -Uri $uri -Headers $headers -ContentType 'application/json' -Body ($body | ConvertTo-Json -Depth 12 -Compress)
    }

    $project = Post $api @{ name = 'caption-smoke' }
    $projectId = $project.id
    $document = @{
        id = [guid]::Empty.ToString(); projectId = $projectId; name = 'captions'; markers = @()
        settings = @{ width = 640; height = 360; rate = @{ num = 30; den = 1 }; sampleRate = 48000; pixelAspect = @{ num = 1; den = 1 }; aspectPolicy = 'fit'; startTimecodeFrames = 0 }
        tracks = @(@{
                id = [guid]::NewGuid().ToString(); kind = 'video'; name = 'V1'; height = 64; locked = $false; enabled = $true; mute = $false; solo = $false
                items = @(@{
                        type = 'caption'; id = [guid]::NewGuid().ToString(); name = 'c'; recordIn = 0; recordOut = 30; text = 'WINDOWS CAPTION'
                        language = 'en'; enabled = $true; fontSizePx = 48; fontColor = '#FFFFFF'; font = 'Montserrat'
                        boxX = 0; boxY = 140; boxW = 640; boxH = 80; style = 'Bold'
                    }, @{
                        type = 'caption'; id = [guid]::NewGuid().ToString(); name = 'd'; recordIn = 30; recordOut = 60; text = 'DEFAULT FONT'
                        language = 'en'; enabled = $true
                    })
            })
    }
    $timeline = Post "$api/$projectId/timelines" @{ name = 'captions'; document = $document }
    $timelineId = if ($timeline.editTimelineId) { $timeline.editTimelineId } else { $timeline.id }
    if (-not $timelineId) { throw "smoke-render: no timeline id in $($timeline | ConvertTo-Json -Depth 3 -Compress)" }

    $queued = Post "$api/$projectId/timelines/$timelineId/render" @{}
    $executionId = $queued.executionId
    if (-not $executionId) { throw "smoke-render: no execution id in $($queued | ConvertTo-Json -Depth 3 -Compress)" }

    $output = Join-Path $Root 'caption-smoke'
    $output = Join-Path $output 'renders'
    $status = $null
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        $status = Invoke-RestMethod -Uri "$api/$projectId/timelines/$timelineId/renders/$executionId" -Headers $headers
        if ($status.status -in @('Passed', 'Failed', 'Cancelled')) { break }
        Start-Sleep -Milliseconds 500
    }
    if ($status.status -ne 'Passed') { throw "smoke-render: the render did not pass within $TimeoutSeconds s: $($status | ConvertTo-Json -Depth 6 -Compress)" }
    $film = Get-ChildItem -Path $output -Filter '*.mp4' -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $film) { throw "smoke-render: no film: $($status | ConvertTo-Json -Depth 6 -Compress)" }

    foreach ($at in @('0.5', '1.5')) {
        $frame = Join-Path $Root "frame-$at.gray"
        & $Ffmpeg -hide_banner -loglevel error -y -ss $at -i $film.FullName -frames:v 1 -f rawvideo -pix_fmt gray $frame
        if ($LASTEXITCODE -ne 0) { throw "smoke-render: ffmpeg exited $LASTEXITCODE" }
        $lit = 0
        foreach ($pixel in [IO.File]::ReadAllBytes($frame)) { if ($pixel -gt 200) { $lit++ } }
        if ($lit -lt 200) { throw "smoke-render: no caption text in the frame at $at s ($lit bright pixels)" }
        Write-Output "smoke-render: $lit bright pixels at $at s"
    }
}
finally {
    if (-not $process.HasExited) {
        Stop-Process -Id $process.Id -Force
        $process.WaitForExit(15000) | Out-Null
    }
}
Write-Output 'smoke-render: ok'
