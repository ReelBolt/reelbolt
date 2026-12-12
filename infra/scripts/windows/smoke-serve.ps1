param(
    [Parameter(Mandatory)][string]$Engine,
    [Parameter(Mandatory)][string]$Root,
    [int]$TimeoutSeconds = 60
)
$ErrorActionPreference = 'Stop'

New-Item -ItemType Directory -Force -Path $Root | Out-Null
$stdout = Join-Path $Root 'serve.out'
$stderr = Join-Path $Root 'serve.err'
$process = Start-Process -FilePath $Engine -ArgumentList @('serve', '--root', $Root, '--port', '0') `
    -RedirectStandardOutput $stdout -RedirectStandardError $stderr -PassThru
try {
    $handshake = $null
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while (-not $handshake -and (Get-Date) -lt $deadline) {
        if ($process.HasExited) { throw "smoke-serve: engine exited $($process.ExitCode)`n$(Get-Content -Raw $stderr)" }
        $line = if (Test-Path $stdout) { Get-Content -Path $stdout -TotalCount 1 } else { $null }
        if ($line) { $handshake = $line | ConvertFrom-Json }
        else { Start-Sleep -Milliseconds 250 }
    }
    if (-not $handshake) { throw "smoke-serve: no handshake within $TimeoutSeconds s`n$(Get-Content -Raw $stderr)" }
    if ($handshake.pid -ne $process.Id) { throw "smoke-serve: handshake pid $($handshake.pid) is not the engine pid $($process.Id)" }
    if ($handshake.url -notmatch '^http://127\.0\.0\.1:\d+') { throw "smoke-serve: handshake url $($handshake.url) is not loopback" }
    if (-not (Test-Path (Join-Path $Root '.reelbolt/engine.json'))) { throw 'smoke-serve: the handshake file was not written' }

    $endpoint = "$($handshake.url.TrimEnd('/'))/api/public/v1/projects"
    $authorised = Invoke-WebRequest -Uri $endpoint -Headers @{ Authorization = "Bearer $($handshake.token)" } -UseBasicParsing
    if ($authorised.StatusCode -ne 200) { throw "smoke-serve: authorised GET answered $($authorised.StatusCode)" }
    $anonymous = Invoke-WebRequest -Uri $endpoint -UseBasicParsing -SkipHttpErrorCheck
    if ($anonymous.StatusCode -ne 401) { throw "smoke-serve: anonymous GET answered $($anonymous.StatusCode), expected 401" }
}
finally {
    if (-not $process.HasExited) {
        Stop-Process -Id $process.Id -Force
        $process.WaitForExit(15000) | Out-Null
    }
}
if (-not $process.HasExited) { throw 'smoke-serve: the engine did not stop' }
Write-Output 'smoke-serve: ok'
