<#
.SYNOPSIS
  Runs update-e2e.ps1 to the end on Linux, with the Windows parts stubbed, and
  checks every tracked PowerShell script for variable names that collide.

.DESCRIPTION
  The local user, the registry policy, msiexec, the installed programs and the
  process list are stubs. The script itself, its local release server and its
  child run for the throwaway user are real. PowerShell names are not case
  sensitive, so a local $inner is the switch parameter $Inner; the check below
  refuses such a pair.
#>
$ErrorActionPreference = 'Stop'

if ($PSVersionTable.PSEdition -eq 'Desktop' -or $IsWindows) {
  Write-Host 'update-e2e.test: skipped, this test stubs Windows and runs elsewhere'
  exit 0
}

$failures = 0
function Assert([bool]$condition, [string]$message) {
  if ($condition) { Write-Host "ok   $message" }
  else { Write-Host "FAIL $message"; $script:failures++ }
}

$repo = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../../..')).Path

$automatic = @('args', 'input', 'host', 'home', 'pid', 'error', 'matches', 'sender', 'event', 'eventargs',
  'psitem', 'pscmdlet', 'myinvocation', 'profile', 'shellid', 'iswindows', 'islinux', 'ismacos')
function Get-NameCollisions([string]$path) {
  $ast = [System.Management.Automation.Language.Parser]::ParseFile($path, [ref]$null, [ref]$null)
  $parameters = @($ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.ParameterAst] }, $true) |
      ForEach-Object { $_.Name.VariablePath.UserPath })
  $assigned = @($ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.AssignmentStatementAst] }, $true) |
      ForEach-Object { $_.Left.FindAll({ param($v) $v -is [System.Management.Automation.Language.VariableExpressionAst] }, $true) | Select-Object -First 1 })
  $assigned += @($ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.ForEachStatementAst] }, $true) |
      ForEach-Object { $_.Variable })
  foreach ($variable in $assigned) {
    if (-not $variable -or -not $variable.VariablePath.IsUnqualified) { continue }
    $name = $variable.VariablePath.UserPath
    $clash = @($parameters | Where-Object { $_ -ieq $name -and $_ -cne $name })
    if ($clash.Count -gt 0) { "${path}:$($variable.Extent.StartLineNumber): `$$name is the parameter `$$($clash[0])" }
    if ($automatic -contains $name.ToLowerInvariant()) { "${path}:$($variable.Extent.StartLineNumber): `$$name is an automatic variable" }
  }
}

$scripts = @(& git -C $repo ls-files '*.ps1')
$collisions = @(foreach ($relative in $scripts) { Get-NameCollisions (Join-Path $repo $relative) })
$collisions | ForEach-Object { Write-Host "     $_" }
Assert ($scripts.Count -gt 0 -and $collisions.Count -eq 0) "no colliding variable names in $($scripts.Count) PowerShell scripts"

$root = Join-Path ([System.IO.Path]::GetTempPath()) ("update-e2e-test-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $root | Out-Null

$stubs = @'
$null = New-PSDrive -Name HKLM -PSProvider FileSystem -Root $env:FAKE_REGISTRY -Scope Global

function Add-Event([string]$line) { Add-Content -LiteralPath $env:FAKE_EVENTS -Value $line }
function Import-Certificate { param($FilePath, $CertStoreLocation) }
function Get-AuthenticodeSignature {
  param([string]$LiteralPath)
  [pscustomobject]@{ Status = $env:FAKE_SIGNATURE; StatusMessage = 'fake signature status' }
}
function New-LocalUser {
  param($Name, $Password, [switch]$PasswordNeverExpires, [switch]$AccountNeverExpires)
  [pscustomobject]@{ Name = $Name; SID = [pscustomobject]@{ Value = 'S-1-5-21-1-2-3-1001' } }
}
function Remove-LocalUser { param($Name) }
function Add-LocalGroupMember { param($SID, $Member) }
function Stop-Service { param($Name, [switch]$Force) }
function icacls.exe { Add-Event "icacls $args"; $global:LASTEXITCODE = 0 }
function Get-ItemProperty {
  [CmdletBinding()] param([string]$LiteralPath, [string]$Name)
  $file = Join-Path $env:FAKE_REGISTRY "value-$Name"
  if (Test-Path -LiteralPath $file) { [pscustomobject]@{ $Name = [int](Get-Content -LiteralPath $file -Raw) } }
}
function Set-ItemProperty {
  param([string]$LiteralPath, [string]$Name, $Value, $Type)
  Add-Event "policy set $Name $Value"
  Set-Content -LiteralPath (Join-Path $env:FAKE_REGISTRY "value-$Name") -Value $Value
}
function Remove-ItemProperty {
  [CmdletBinding()] param([string]$LiteralPath, [string]$Name)
  Add-Event "policy removed $Name"
  Remove-Item -LiteralPath (Join-Path $env:FAKE_REGISTRY "value-$Name")
}

function Start-Process {
  param([string]$FilePath, $ArgumentList, [string]$WorkingDirectory, [switch]$Wait, [switch]$PassThru)
  $update = Join-Path $env:LOCALAPPDATA 'ReelBolt/update'
  if ($FilePath -eq 'msiexec.exe') {
    $log = ([string]$ArgumentList[-1]).Trim('"')
    Set-Content -LiteralPath $log -Value "fake msiexec exit $env:FAKE_MSI_EXIT"
    Add-Event "msiexec $($ArgumentList[0]) $($ArgumentList[2])"
    if ($env:FAKE_MSI_EXIT -eq '0') {
      $install = Join-Path $env:LOCALAPPDATA 'ReelBolt/Runner'
      New-Item -ItemType Directory -Force -Path $install, (Join-Path $update 'activity') | Out-Null
      Set-Content -LiteralPath (Join-Path $install 'version') -Value '1.0.0'
      Copy-Item -LiteralPath $env:FAKE_RUNNER -Destination (Join-Path $install 'reelbolt-runner.exe')
      Set-Content -LiteralPath (Join-Path $install 'reelbolt-runner-desktop.exe') -Value 'desktop'
      & chmod +x (Join-Path $install 'reelbolt-runner.exe')
    }
    return [pscustomobject]@{ ExitCode = [int]$env:FAKE_MSI_EXIT }
  }
  Add-Event "start $(Split-Path -Leaf $FilePath) $ArgumentList"
  Set-Content -LiteralPath (Join-Path $update 'activity/4242') -Value 'idle'
}

function Get-Process {
  [CmdletBinding()] param($Name, [switch]$IncludeUserName)
  if (-not $env:LOCALAPPDATA) { return }
  $desktop = Join-Path $env:LOCALAPPDATA 'ReelBolt\Runner\reelbolt-runner-desktop.exe'
  if (Test-Path -LiteralPath $desktop) {
    [pscustomobject]@{ Id = 4242; Name = 'reelbolt-runner-desktop'; Path = $desktop; StartTime = Get-Date; UserName = "PC\nobody" }
  }
}
function Stop-Process {
  [CmdletBinding()] param([Parameter(ValueFromPipeline = $true)]$InputObject, $Id, [switch]$Force)
  process { Add-Event 'stop process' }
}

function Start-AsUser([string]$file, [string]$commandLine, [string]$workingDirectory, [string]$userName, [securestring]$userPassword, [int]$waitSeconds) {
  Add-Event "run as $userName"
  if ($commandLine -notmatch '-File "([^"]+)" (.*)$') { throw "unexpected command line: $commandLine" }
  $childScript = $Matches[1]
  $rest = $Matches[2]
  $saved = $env:LOCALAPPDATA
  $env:LOCALAPPDATA = Join-Path $env:FAKE_PROFILES "$userName/AppData/Local"
  New-Item -ItemType Directory -Force -Path $env:LOCALAPPDATA | Out-Null
  try {
    & (Join-Path $PSHOME 'pwsh') -NoProfile -Command ". '$env:FAKE_STUBS'; & '$childScript' $rest; exit `$LASTEXITCODE" | Out-Null
    return $LASTEXITCODE
  } finally {
    $env:LOCALAPPDATA = $saved
  }
}
'@

$fakeRunner = @'
#!/bin/sh
dir=$(dirname -- "$0")
update="$dir/../update"
case "$1 $2" in
"version ") echo "reelbolt-runner $(cat "$dir/version")" ;;
"update --check")
	offered=$(curl -fsS "http://127.0.0.1:$FAKE_PORT/ReelBolt/reelbolt/releases/download/runner-update-stable/manifest.json") || exit 1
	echo "install kind msi"
	if [ "$offered" = "$(cat "$dir/version")" ]; then echo "up-to-date"; else echo "update $offered"; fi ;;
"update --apply")
	if [ -n "$FAKE_APPLY_ERROR" ]; then
		echo "$FAKE_APPLY_ERROR" >&2
		exit 1
	fi
	echo 1.1.0 >"$dir/version"
	mkdir -p "$update/1.1.0"
	echo "fake installer log" >"$update/1.1.0/setup.msi.log"
	echo 0 >"$update/msi-result.txt" ;;
*) exit 2 ;;
esac
'@

function Invoke-Scenario([string]$name, [string[]]$extra, [string]$msiExit, [string]$applyError = '', [string]$signature = 'Valid') {
  $case = Join-Path $root $name
  $serve = Join-Path $case 'serve'
  $feed = Join-Path $serve 'ReelBolt/reelbolt/releases/download/runner-update-stable'
  $registry = Join-Path $case 'registry'
  $logs = Join-Path $case 'logs'
  $local = Join-Path $case ("profiles/Zo" + [char]0x00E9 + [char]0x2019 + "me/AppData/Local")
  New-Item -ItemType Directory -Force -Path $feed, $registry, $local, (Join-Path $case 'programdata') | Out-Null
  Set-Content -LiteralPath (Join-Path $feed 'manifest.json') -Value '1.1.0' -NoNewline
  Set-Content -LiteralPath (Join-Path $feed 'manifest.json.sig') -Value 'sig'
  Set-Content -LiteralPath (Join-Path $case 'a.msi') -Value 'msi'
  Set-Content -LiteralPath (Join-Path $case 'test.cer') -Value 'cer'
  $releaseB = Join-Path $serve 'ReelBolt/reelbolt/releases/download/runner/v1.1.0'
  New-Item -ItemType Directory -Force -Path $releaseB | Out-Null
  Set-Content -LiteralPath (Join-Path $releaseB 'b.msi') -Value 'msi'
  Set-Content -LiteralPath (Join-Path $case 'stubs.ps1') -Value $stubs -Encoding utf8BOM
  Set-Content -LiteralPath (Join-Path $case 'fake-runner') -Value $fakeRunner.Replace("`r", '')

  $source = Join-Path $PSScriptRoot 'update-e2e.ps1'
  $ast = [System.Management.Automation.Language.Parser]::ParseFile($source, [ref]$null, [ref]$null)
  $seam = $ast.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'Start-AsUser' }, $true)
  $text = [System.IO.File]::ReadAllText($source)
  $text = $text.Remove($seam.Extent.StartOffset, $seam.Extent.EndOffset - $seam.Extent.StartOffset)
  $underTest = Join-Path $case 'update-e2e.ps1'
  [System.IO.File]::WriteAllText($underTest, $text)

  $listener = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, 0)
  $listener.Start()
  $port = $listener.LocalEndpoint.Port
  $listener.Stop()

  $environment = @{
    LOCALAPPDATA = $local; ProgramData = (Join-Path $case 'programdata'); SystemRoot = (Join-Path $case 'windows')
    COMPUTERNAME = 'PC'; FAKE_REGISTRY = $registry; FAKE_EVENTS = (Join-Path $case 'events.txt')
    FAKE_PROFILES = (Join-Path $case 'profiles'); FAKE_STUBS = (Join-Path $case 'stubs.ps1')
    FAKE_RUNNER = (Join-Path $case 'fake-runner'); FAKE_PORT = "$port"; FAKE_MSI_EXIT = $msiExit
    FAKE_APPLY_ERROR = $applyError; FAKE_SIGNATURE = $signature
  }
  foreach ($key in $environment.Keys) { Set-Item -Path "Env:$key" -Value $environment[$key] }

  $call = ". './stubs.ps1'; ./update-e2e.ps1 -MsiA a.msi -ServeRoot serve -ExpectVersion 1.1.0 -Port $port -TrustCertificate test.cer -LogDir logs -TimeoutSeconds 30 $($extra -join ' '); exit `$LASTEXITCODE"
  Push-Location -LiteralPath $case
  try {
    $output = (& (Join-Path $PSHOME 'pwsh') -NoProfile -Command $call 2>&1 | ForEach-Object { [string]$_ }) -join "`n"
    $code = $LASTEXITCODE
  } finally {
    Pop-Location
  }
  $events = if (Test-Path -LiteralPath $environment.FAKE_EVENTS) { Get-Content -LiteralPath $environment.FAKE_EVENTS -Raw } else { '' }
  [pscustomobject]@{ Code = $code; Output = $output; Events = $events; Logs = $logs }
}

function Show([object]$run) { Write-Host $run.Output; Write-Host $run.Events }

try {
  $run = Invoke-Scenario 'as-user' @() '0'
  $passed = $run.Code -eq 0 -and $run.Output -match 'update-e2e: PASS'
  Assert $passed 'the run as the throwaway user passes to the end'
  if (-not $passed) { Show $run }
  Assert ($run.Events -match 'policy set DisableMSI 0' -and $run.Events -match 'policy removed DisableMSI') 'the policy is set for the run and removed after it'
  Assert ($run.Events -match [regex]::Escape('*S-1-5-21-1-2-3-1001:(OI)(CI)M')) 'the shared folder is granted to the user'
  Assert ((Test-Path -LiteralPath (Join-Path $run.Logs 'result.txt.log')) -and (Test-Path -LiteralPath (Join-Path $run.Logs 'setup.msi.log'))) 'the transcript and the update installer log are collected'

  $run = Invoke-Scenario 'current-user' @("-AsUser ''") '0'
  $passed = $run.Code -eq 0 -and $run.Output -match 'update-e2e: PASS'
  Assert $passed 'the run as the current user passes to the end'
  if (-not $passed) { Show $run }

  $run = Invoke-Scenario 'refused-install' @() '1625'
  Assert ($run.Code -eq 1 -and $run.Output -match 'msiexec A exited 1625') 'a refused install fails the script with the msiexec code'
  Assert ($run.Events -match 'policy removed DisableMSI') 'the policy is removed after a failure'
  Assert (Test-Path -LiteralPath (Join-Path $run.Logs 'reelbolt-e2e-install-a.log')) 'the installer log of the failed run is collected'

  $run = Invoke-Scenario 'failed-apply' @() '0' 'fake: the signature was refused'
  Assert ($run.Code -eq 1 -and $run.Output -match 'update --apply exited 1: [\s\S]*fake: the signature was refused') 'a failed apply prints what the runner said'
  Assert ($run.Output -match 'update-e2e: state of ') 'a failure lists the update state'

  $run = Invoke-Scenario 'bad-signature' @() '0' '' 'UnknownError'
  Assert ($run.Code -eq 1 -and $run.Output -match 'does not accept the signature') 'an installer Windows does not accept stops the run before anything is installed'
  Assert ($run.Events -notmatch 'msiexec') 'nothing is installed after a refused signature'
} finally {
  Remove-Item -Recurse -Force -LiteralPath $root -ErrorAction SilentlyContinue
}

if ($failures -gt 0) { Write-Host "update-e2e.test: $failures failed"; exit 1 }
Write-Host 'update-e2e.test: passed'
exit 0
