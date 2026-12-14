<#
.SYNOPSIS
  End-to-end check of the Windows MSI self-update on a disposable machine
  (windows-latest, run as an administrator).

  windows-latest is Windows Server, where Windows Installer refuses a standard
  user's install with error 1625 unless the policy DisableMSI is 0, the desktop
  Windows default. With -AsUser the script sets that value for the run and puts
  the previous one back.

.DESCRIPTION
  Serves release B and its signed manifest on http://127.0.0.1:<Port>, then,
  as a throwaway local user whose name holds a non-ASCII letter and a
  typographic apostrophe (so %LOCALAPPDATA%, the install folder, the update
  cache, the configuration and the installer log all live below such a path):

    1. installs release A from its MSI;
    2. starts the desktop app from the install folder, as an idle sibling;
    3. runs "reelbolt-runner update --apply" and waits for the installer
       helper to record msiexec exit code 0;
    4. asserts the installed runner reports B, B offers no further update,
       and the desktop app is running again, started after the install.

  The inputs are prepared on Linux:

    1. Build A and B WITHOUT -tags release, each stamped with
         reelbolt-manifest ldflags -version <v> -current-key <test key> \
           -release-download-base http://127.0.0.1:<Port>/ReelBolt/reelbolt/releases/download
       (a release build refuses a loopback host; a non-release build keeps the
       Authenticode check, so the MSIs must be signed by a certificate this
       machine trusts: pass its public part as -TrustCertificate).
    2. Package both MSIs, sign them, then lay out -ServeRoot exactly as the URLs:
         <ServeRoot>/ReelBolt/reelbolt/releases/download/runner/v<B>/<B msi>
         <ServeRoot>/ReelBolt/reelbolt/releases/download/runner-update-<Channel>/manifest.json
         <ServeRoot>/ReelBolt/reelbolt/releases/download/runner-update-<Channel>/manifest.json.sig
       with manifest.json from "reelbolt-manifest assemble-release" (or
       assemble) using -url-base http://127.0.0.1:<Port>/ReelBolt/reelbolt/releases/download/runner/v<B>,
       signed with "reelbolt-manifest sign".

.PARAMETER MsiA
  The MSI of the older release, installed first.

.PARAMETER ServeRoot
  The directory served at http://127.0.0.1:<Port>/, laid out as above.

.PARAMETER ExpectVersion
  The version B reports ("reelbolt-runner version").

.PARAMETER Port
  The port A and B were stamped with.

.PARAMETER Channel
  stable (default) or beta.

.PARAMETER TrustCertificate
  Optional .cer of the test code-signing certificate; imported into the
  machine's Root and TrustedPublisher stores so WinVerifyTrust accepts the MSIs.

.PARAMETER TimeoutSeconds
  How long to wait for the helper to install B. Default 300.

.PARAMETER AsUser
  The local user the install runs as; created and removed by the script.
  Default "Zo" + U+00E9 + U+2019 + "e2e". Pass "" to run as the current user instead.

.PARAMETER LogDir
  Optional directory that receives the transcript, the installer logs and the
  update helper's files, so a failed run can be diagnosed afterwards.

.PARAMETER SkipRelaunch
  Do not start the desktop app before the update, for a machine with no
  interactive session to show it in.

.EXAMPLE
  powershell -File runner/build/windows/update-e2e.ps1 -MsiA a.msi -ServeRoot serve -ExpectVersion 1.1.0 -Port 18080 -TrustCertificate test.cer
#>
param(
  [Parameter(Mandatory = $true)][string]$MsiA,
  [Parameter(Mandatory = $true)][string]$ServeRoot,
  [Parameter(Mandatory = $true)][string]$ExpectVersion,
  [Parameter(Mandatory = $true)][int]$Port,
  [string]$Channel = 'stable',
  [string]$TrustCertificate = '',
  [int]$TimeoutSeconds = 300,
  [string]$AsUser = ('Zo' + [char]0x00E9 + [char]0x2019 + 'e2e'),
  [switch]$SkipRelaunch,
  [string]$LogDir = '',
  [switch]$Inner,
  [string]$ResultPath = ''
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)

function Step([string]$message) { Write-Host "update-e2e: $message" }

function Invoke-Native([string]$exe, [string[]]$arguments) {
  $saved = $ErrorActionPreference
  $ErrorActionPreference = 'Continue'
  try {
    $lines = & $exe @arguments 2>&1 | ForEach-Object { [string]$_ }
    $code = $LASTEXITCODE
  } finally {
    $ErrorActionPreference = $saved
  }
  [pscustomobject]@{ Output = ($lines -join [Environment]::NewLine); ExitCode = $code }
}

function Copy-Diagnostics([string]$destination) {
  if (-not $destination) { return }
  New-Item -ItemType Directory -Force -Path $destination | Out-Null
  Copy-Item -LiteralPath (Join-Path $env:LOCALAPPDATA 'reelbolt-e2e-install-a.log') -Destination $destination -Force -ErrorAction SilentlyContinue
  Copy-LogFiles (Join-Path $env:LOCALAPPDATA 'ReelBolt\update') $destination
}

function Copy-LogFiles([string]$source, [string]$destination) {
  Get-ChildItem -LiteralPath $source -Recurse -File -ErrorAction SilentlyContinue |
    Where-Object { @('.log', '.txt', '.ps1') -contains $_.Extension -and $_.Name -ne 'update-e2e.ps1' } |
    Copy-Item -Destination $destination -Force -ErrorAction SilentlyContinue
}

function Show-UpdateState {
  $update = Join-Path $env:LOCALAPPDATA 'ReelBolt\update'
  Write-Host "update-e2e: state of $update"
  Get-ChildItem -LiteralPath $update -Recurse -File -ErrorAction SilentlyContinue |
    ForEach-Object { Write-Host "  $($_.FullName) ($($_.Length) bytes)" }
  Get-ChildItem -LiteralPath $update -Recurse -File -ErrorAction SilentlyContinue |
    Where-Object { @('msi-result.txt', 'attempt.json') -contains $_.Name -or $_.Directory.Name -eq 'activity' } |
    ForEach-Object { Write-Host "  $($_.Name): $([string](Get-Content -LiteralPath $_.FullName -Raw -ErrorAction SilentlyContinue))" }
  Get-ChildItem -LiteralPath $update -Recurse -File -Filter '*.log' -ErrorAction SilentlyContinue |
    ForEach-Object {
      Write-Host "update-e2e: last lines of $($_.Name)"
      Get-Content -LiteralPath $_.FullName -Tail 40 -ErrorAction SilentlyContinue | Write-Host
    }
}

function Start-AsUser([string]$file, [string]$commandLine, [string]$workingDirectory, [string]$userName, [securestring]$userPassword, [int]$waitSeconds) {
  $start = [System.Diagnostics.ProcessStartInfo]::new($file, $commandLine)
  $start.UseShellExecute = $false
  $start.UserName = $userName
  $start.Domain = $env:COMPUTERNAME
  $start.Password = $userPassword
  $start.LoadUserProfile = $true
  $start.WorkingDirectory = $workingDirectory
  $child = [System.Diagnostics.Process]::Start($start)
  if (-not $child.WaitForExit($waitSeconds * 1000)) {
    $child.Kill()
    throw "the run as $userName did not finish within $waitSeconds s"
  }
  return $child.ExitCode
}

function Invoke-Install {
  $installDir = $null
  try {
    if ($AsUser -and $env:LOCALAPPDATA -notmatch '[^\x00-\x7F]') { throw "the profile path $env:LOCALAPPDATA is plain ASCII" }
    Step "profile $env:LOCALAPPDATA"

    Step "install A"
    $logA = Join-Path $env:LOCALAPPDATA 'reelbolt-e2e-install-a.log'
    $p = Start-Process -FilePath msiexec.exe -ArgumentList @('/i', "`"$MsiA`"", '/qn', '/norestart', '/l*v', "`"$logA`"") -Wait -PassThru
    if ($p.ExitCode -ne 0) {
      Get-Content -LiteralPath $logA -Tail 40 -ErrorAction SilentlyContinue | Write-Host
      throw "msiexec A exited $($p.ExitCode); see $logA"
    }

    $installDir = Join-Path $env:LOCALAPPDATA 'ReelBolt\Runner'
    $runner = Join-Path $installDir 'reelbolt-runner.exe'
    $desktop = Join-Path $installDir 'reelbolt-runner-desktop.exe'
    if (-not (Test-Path -LiteralPath $runner)) { throw "$runner was not installed" }
    $before = (Invoke-Native $runner @('version')).Output.Trim()
    Step "A reports: $before"
    if ($before -match [regex]::Escape($ExpectVersion)) { throw "A already reports $ExpectVersion" }

    if (-not $SkipRelaunch) {
      Step "start the desktop app as an idle sibling"
      Start-Process -FilePath $desktop -ArgumentList '--background' -WorkingDirectory $installDir | Out-Null
      $activityDir = Join-Path $env:LOCALAPPDATA 'ReelBolt\update\activity'
      $deadline = (Get-Date).AddSeconds(60)
      while (-not (Get-ChildItem -LiteralPath $activityDir -ErrorAction SilentlyContinue)) {
        if ((Get-Date) -gt $deadline) { throw "the desktop app did not publish that it is idle" }
        Start-Sleep -Milliseconds 500
      }
    }

    $result = Join-Path $env:LOCALAPPDATA 'ReelBolt\update\msi-result.txt'
    Remove-Item -LiteralPath $result -Force -ErrorAction SilentlyContinue

    Step "check, then apply"
    $check = (Invoke-Native $runner @('update', '--check')).Output
    Write-Host $check
    if ($check -notmatch 'install kind msi') { throw "the MSI install was not recognised: $check" }
    $apply = Invoke-Native $runner @('update', '--apply')
    Write-Host $apply.Output
    if ($apply.ExitCode -ne 0) { throw "update --apply exited $($apply.ExitCode): $($apply.Output)" }

    Step "wait for the installer helper"
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while (-not (Test-Path -LiteralPath $result)) {
      if ((Get-Date) -gt $deadline) { throw "the helper wrote no result within $TimeoutSeconds s" }
      Start-Sleep -Seconds 2
    }
    $installedAt = (Get-Item -LiteralPath $result).LastWriteTime
    $code = ([string](Get-Content -LiteralPath $result -Raw)).Trim()
    if ($code -ne '0') { throw "msiexec exit code $code" }

    $after = (Invoke-Native $runner @('version')).Output.Trim()
    Step "installed runner reports: $after"
    if ($after -notmatch [regex]::Escape($ExpectVersion)) { throw "B is not installed, the runner reports: $after" }
    $again = (Invoke-Native $runner @('update', '--check')).Output
    if ($again -notmatch 'up-to-date') { throw "B still offers an update: $again" }

    if (-not $SkipRelaunch) {
      Step "the desktop app is started again on B"
      $deadline = (Get-Date).AddSeconds(60)
      $relaunched = $null
      while (-not $relaunched) {
        $relaunched = Get-Process -Name 'reelbolt-runner-desktop' -ErrorAction SilentlyContinue |
          Where-Object { $_.Path -ieq $desktop -and $_.StartTime -ge $installedAt.AddSeconds(-5) } | Select-Object -First 1
        if (-not $relaunched -and (Get-Date) -gt $deadline) { throw "the desktop app was not started again" }
        if (-not $relaunched) { Start-Sleep -Seconds 1 }
      }
      if ((Get-Item -LiteralPath $desktop).LastWriteTime -gt $relaunched.StartTime) { throw "the relaunched desktop app predates the new binary" }
    }
    Step "PASS"
    return 0
  } catch {
    Write-Host "update-e2e: FAIL: $_"
    Show-UpdateState
    return 1
  } finally {
    $collect = $LogDir
    if ($Inner) { $collect = Split-Path -Parent $ResultPath }
    Copy-Diagnostics $collect
    if ($installDir) {
      Get-Process -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith($installDir, [System.StringComparison]::OrdinalIgnoreCase) } |
        Stop-Process -Force -ErrorAction SilentlyContinue
    }
  }
}

if ($Inner) {
  Start-Transcript -LiteralPath "$ResultPath.log" -Force | Out-Null
  $code = @(Invoke-Install)[-1]
  Stop-Transcript | Out-Null
  Set-Content -LiteralPath $ResultPath -Value $code -Encoding ASCII
  exit $code
}

$MsiA = (Resolve-Path -LiteralPath $MsiA).Path
$ServeRoot = (Resolve-Path -LiteralPath $ServeRoot).Path
if ($LogDir) {
  $LogDir = (New-Item -ItemType Directory -Force -Path $LogDir).FullName
}
$manifestPath = Join-Path $ServeRoot "ReelBolt\reelbolt\releases\download\runner-update-$Channel\manifest.json"
foreach ($required in @($manifestPath, "$manifestPath.sig")) {
  if (-not (Test-Path -LiteralPath $required)) { Write-Host "update-e2e: FAIL: $required is missing"; exit 1 }
}

if ($TrustCertificate) {
  Step "trust the test signing certificate"
  $TrustCertificate = (Resolve-Path -LiteralPath $TrustCertificate).Path
  Import-Certificate -FilePath $TrustCertificate -CertStoreLocation Cert:\LocalMachine\Root | Out-Null
  Import-Certificate -FilePath $TrustCertificate -CertStoreLocation Cert:\LocalMachine\TrustedPublisher | Out-Null
}

Step "serve $ServeRoot on 127.0.0.1:$Port"
$server = Start-Job -ArgumentList $ServeRoot, $Port -ScriptBlock {
  param($root, $port)
  $listener = [System.Net.HttpListener]::new()
  $listener.Prefixes.Add("http://127.0.0.1:$port/")
  $listener.Start()
  while ($listener.IsListening) {
    $pending = $listener.GetContextAsync()
    while (-not $pending.Wait(200)) {}
    $ctx = $pending.Result
    try {
      $rel = [System.Uri]::UnescapeDataString($ctx.Request.Url.AbsolutePath).TrimStart('/').Replace('/', [string][System.IO.Path]::DirectorySeparatorChar)
      $file = Join-Path $root $rel
      if ($rel -notmatch '\.\.' -and (Test-Path -LiteralPath $file -PathType Leaf)) {
        $bytes = [System.IO.File]::ReadAllBytes($file)
        $ctx.Response.ContentLength64 = $bytes.Length
        $ctx.Response.OutputStream.Write($bytes, 0, $bytes.Length)
      } else {
        $ctx.Response.StatusCode = 404
      }
      $ctx.Response.Close()
    } catch {
      $ctx.Response.Abort()
    }
  }
}

$exitCode = 1
$shared = Join-Path $env:ProgramData 'reelbolt-update-e2e'
$policyKey = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\Installer'
$policyChanged = $false
$policyBefore = $null
try {
  $deadline = (Get-Date).AddSeconds(30)
  while ($true) {
    try {
      Invoke-WebRequest -UseBasicParsing -Uri "http://127.0.0.1:$Port/ReelBolt/reelbolt/releases/download/runner-update-$Channel/manifest.json" | Out-Null
      break
    } catch {
      if ((Get-Date) -gt $deadline) { throw "the local release server did not start" }
      Start-Sleep -Milliseconds 300
    }
  }

  if ($TrustCertificate) {
    $releaseB = Join-Path $ServeRoot "ReelBolt\reelbolt\releases\download\runner\v$ExpectVersion"
    $installers = @($MsiA) + @(Get-ChildItem -LiteralPath $releaseB -Filter '*.msi' -File | ForEach-Object { $_.FullName })
    foreach ($installer in $installers) {
      $signature = Get-AuthenticodeSignature -LiteralPath $installer
      if ([string]$signature.Status -ne 'Valid') { throw "Windows does not accept the signature of ${installer}: $($signature.Status) $($signature.StatusMessage)" }
      Step "signature of $(Split-Path -Leaf $installer) is valid"
    }
  }

  if (-not $AsUser) {
    $exitCode = @(Invoke-Install)[-1]
  } else {
    Step "run as the local user $AsUser"
    $password = 'Rb!' + [guid]::NewGuid().ToString('N') + 'x9'
    $secure = ConvertTo-SecureString $password -AsPlainText -Force
    Remove-LocalUser -Name $AsUser -ErrorAction SilentlyContinue
    $user = New-LocalUser -Name $AsUser -Password $secure -PasswordNeverExpires -AccountNeverExpires
    Add-LocalGroupMember -SID 'S-1-5-32-545' -Member $user -ErrorAction SilentlyContinue

    if (-not (Test-Path -LiteralPath $policyKey)) { New-Item -Path $policyKey -Force | Out-Null }
    $policyBefore = (Get-ItemProperty -LiteralPath $policyKey -Name DisableMSI -ErrorAction SilentlyContinue).DisableMSI
    Step "allow per-user installs for a standard user (DisableMSI was '$policyBefore', set to 0)"
    Set-ItemProperty -LiteralPath $policyKey -Name DisableMSI -Value 0 -Type DWord
    $policyChanged = $true
    Stop-Service -Name msiserver -Force -ErrorAction SilentlyContinue

    New-Item -ItemType Directory -Force -Path $shared | Out-Null
    $grant = Invoke-Native 'icacls.exe' @($shared, '/grant', "*$($user.SID.Value):(OI)(CI)M")
    if ($grant.ExitCode -ne 0) { throw "icacls exited $($grant.ExitCode): $($grant.Output)" }
    $msiCopy = Join-Path $shared 'a.msi'
    $scriptCopy = Join-Path $shared 'update-e2e.ps1'
    Copy-Item -LiteralPath $MsiA -Destination $msiCopy -Force
    Copy-Item -LiteralPath $PSCommandPath -Destination $scriptCopy -Force
    $resultFile = Join-Path $shared 'result.txt'
    Remove-Item -LiteralPath $resultFile, "$resultFile.log" -Force -ErrorAction SilentlyContinue

    $innerArgs = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$scriptCopy`"", '-Inner',
      '-MsiA', "`"$msiCopy`"", '-ServeRoot', "`"$ServeRoot`"", '-ExpectVersion', $ExpectVersion, '-Port', $Port,
      '-Channel', $Channel, '-TimeoutSeconds', $TimeoutSeconds, '-ResultPath', "`"$resultFile`"")
    if ($SkipRelaunch) { $innerArgs += '-SkipRelaunch' }
    $powershell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $childExit = Start-AsUser $powershell ($innerArgs -join ' ') $shared $AsUser $secure ($TimeoutSeconds + 600)
    if (Test-Path -LiteralPath "$resultFile.log") { Get-Content -LiteralPath "$resultFile.log" -Encoding UTF8 | Write-Host }
    if (Test-Path -LiteralPath $resultFile) { $exitCode = [int]([string](Get-Content -LiteralPath $resultFile -Raw)).Trim() }
    else { Write-Host "update-e2e: FAIL: the run as $AsUser wrote no result (exit code $childExit)" }
  }
} catch {
  Write-Host "update-e2e: FAIL: $_"
  $exitCode = 1
} finally {
  Stop-Job $server -ErrorAction SilentlyContinue
  Remove-Job $server -Force -ErrorAction SilentlyContinue
  if ($AsUser) {
    Get-Process -IncludeUserName -ErrorAction SilentlyContinue | Where-Object { $_.UserName -like "*\$AsUser" } |
      Stop-Process -Force -ErrorAction SilentlyContinue
    Remove-LocalUser -Name $AsUser -ErrorAction SilentlyContinue
    if ($LogDir) {
      Copy-LogFiles $shared $LogDir
    }
  }
  if ($policyChanged) {
    if ($null -eq $policyBefore) { Remove-ItemProperty -LiteralPath $policyKey -Name DisableMSI -ErrorAction SilentlyContinue }
    else { Set-ItemProperty -LiteralPath $policyKey -Name DisableMSI -Value $policyBefore -Type DWord }
  }
}
exit $exitCode
