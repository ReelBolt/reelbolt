param(
    [Parameter(Mandatory = $true)][string]$Project,
    [Parameter(Mandatory = $true)][string]$Name
)

$ErrorActionPreference = 'Stop'
$results = Join-Path (Get-Location) 'TestResults'
$trx = Join-Path $results "$Name.trx"
if (Test-Path $trx) { Remove-Item $trx -Force }

& dotnet test $Project -c Release --no-restore --no-build --logger "trx;LogFileName=$Name.trx" --results-directory $results
$testExit = $LASTEXITCODE

if (-not (Test-Path $trx)) { throw "$Name produced no trx file (dotnet test exit $testExit)" }

[xml]$doc = Get-Content -Raw $trx
$total = [int]$doc.TestRun.ResultSummary.Counters.total
if ($total -lt 1) { throw "$Name ran zero tests" }
Write-Output "$Name ran $total tests"

if ($testExit -ne 0) { throw "$Name failed (dotnet test exit $testExit)" }
