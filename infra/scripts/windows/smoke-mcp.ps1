param(
    [Parameter(Mandatory)][string]$Engine,
    [Parameter(Mandatory)][string]$Root,
    [int]$TimeoutSeconds = 60
)
$ErrorActionPreference = 'Stop'

New-Item -ItemType Directory -Force -Path $Root | Out-Null
$info = New-Object System.Diagnostics.ProcessStartInfo
$info.FileName = $Engine
$info.ArgumentList.Add('mcp')
$info.ArgumentList.Add('--root')
$info.ArgumentList.Add($Root)
$info.RedirectStandardInput = $true
$info.RedirectStandardOutput = $true
$info.RedirectStandardError = $true
$info.UseShellExecute = $false
$info.StandardInputEncoding = New-Object System.Text.UTF8Encoding($false)
$process = [System.Diagnostics.Process]::Start($info)

function Send([hashtable]$message) {
    $process.StandardInput.WriteLine(($message | ConvertTo-Json -Depth 10 -Compress))
    $process.StandardInput.Flush()
}

function ReadResponse([int]$id) {
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        $pending = $process.StandardOutput.ReadLineAsync()
        if (-not $pending.Wait([int](($deadline - (Get-Date)).TotalMilliseconds))) { break }
        $line = $pending.Result
        if ($null -eq $line) { throw "smoke-mcp: stdout closed before response $id`n$($process.StandardError.ReadToEnd())" }
        $message = $line | ConvertFrom-Json
        if ($message.id -eq $id) { return $message }
    }
    throw "smoke-mcp: no response $id within $TimeoutSeconds s"
}

try {
    Send @{ jsonrpc = '2.0'; id = 1; method = 'initialize'; params = @{
        protocolVersion = '2025-03-26'; capabilities = @{}; clientInfo = @{ name = 'windows-smoke'; version = '0' } } }
    $initialize = ReadResponse 1
    if ($initialize.error -or -not $initialize.result.serverInfo) { throw "smoke-mcp: initialize failed: $($initialize | ConvertTo-Json -Depth 5 -Compress)" }
    Send @{ jsonrpc = '2.0'; method = 'notifications/initialized' }
    Send @{ jsonrpc = '2.0'; id = 2; method = 'tools/list'; params = @{} }
    $tools = ReadResponse 2
    if ($tools.error -or @($tools.result.tools).Count -lt 1) { throw 'smoke-mcp: tools/list returned no tools' }
    Write-Output "smoke-mcp: ok ($(@($tools.result.tools).Count) tools)"
}
finally {
    if (-not $process.HasExited) {
        $process.StandardInput.Close()
        if (-not $process.WaitForExit(15000)) { $process.Kill($true) }
    }
}
