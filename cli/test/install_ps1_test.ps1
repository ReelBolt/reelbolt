$ErrorActionPreference = 'Stop'

$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$script = (Resolve-Path (Join-Path $here '../install.ps1')).Path
$shell = if ($PSVersionTable.PSEdition -eq 'Core') { (Get-Command pwsh).Source } else { (Get-Command powershell).Source }
$root = Join-Path ([System.IO.Path]::GetTempPath()) ("reelbolt-ps1-test-" + [System.Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $root | Out-Null

$version = '9.9.9'
$archive = "reelbolt_${version}_windows_amd64.zip"
$release = Join-Path $root 'release'
$stage = Join-Path $root 'stage'
New-Item -ItemType Directory -Path $release, $stage | Out-Null
Set-Content -Path (Join-Path $stage 'reelbolt.exe') -Value 'fake reelbolt'
Compress-Archive -Path (Join-Path $stage 'reelbolt.exe') -DestinationPath (Join-Path $release $archive)
$hash = (Get-FileHash -Algorithm SHA256 -LiteralPath (Join-Path $release $archive)).Hash.ToLowerInvariant()
Set-Content -Path (Join-Path $release 'SHA256SUMS') -Value "$hash  $archive"
Set-Content -Path (Join-Path $root 'listing.json') -Value '[{"tag_name": "runner-v0.3.0"}, {"tag_name": "cli/v9.9.9"}, {"tag_name": "cli/v9.9.8"}]'
Set-Content -Path (Join-Path $root 'listing-nocli.json') -Value '[{"tag_name": "runner-v0.3.0"}]'

$keyDir = Join-Path $root 'keys'
New-Item -ItemType Directory -Path $keyDir | Out-Null
foreach ($name in 'release', 'other') {
  $keyPath = Join-Path $keyDir "$name.key"
  Start-Process -FilePath (Get-Command ssh-keygen).Source -ArgumentList ('-q -t ed25519 -N "" -f "' + $keyPath + '"') -Wait -NoNewWindow | Out-Null
}
$pub = (Get-Content -Raw (Join-Path $keyDir 'release.key.pub')).Trim() -split ' '
$allowed = Join-Path $root 'allowed_signers'
Set-Content -Path $allowed -Value ('release@reelbolt.ai namespaces="reelbolt-release" ' + $pub[0] + ' ' + $pub[1])

function Sign-Sums([string]$KeyName) {
  Remove-Item -ErrorAction SilentlyContinue (Join-Path $release 'SHA256SUMS.sig')
  Push-Location $release
  try { & ssh-keygen -Y sign -q -f (Join-Path $keyDir "$KeyName.key") -n reelbolt-release SHA256SUMS | Out-Null } finally { Pop-Location }
}
Sign-Sums 'release'

$placeholderScript = Join-Path $root 'install-placeholder.ps1'
$realKey = [regex]::Match((Get-Content -Raw $script), 'ssh-ed25519 [A-Za-z0-9+/=]+').Value
(Get-Content -Raw $script).Replace($realKey, 'ssh-ed25519 PLACEHOLDER_REPLACE_WITH_RELEASE_PUBLIC_KEY') | Set-Content -NoNewline -Path $placeholderScript

$failures = 0
function Check([string]$Name, [bool]$Ok) {
  if ($Ok) { Write-Host "ok   $Name" } else { Write-Host "FAIL $Name"; $script:failures++ }
}

function Invoke-Installer([hashtable]$Environment, [string[]]$Arguments, [bool]$ThroughIex = $false, [string]$ScriptPath = $script) {
  $saved = @{}
  $base = @{
    REELBOLT_RELEASE_BASE = $release
    REELBOLT_RELEASES_API = (Join-Path $root 'listing.json')
    REELBOLT_NO_MODIFY_PATH = '1'
    REELBOLT_TEST_ALLOWED_SIGNERS = $allowed
    REELBOLT_INSECURE_SKIP_SIGNATURE = ''
  }
  foreach ($key in $Environment.Keys) { $base[$key] = $Environment[$key] }
  foreach ($key in $base.Keys) {
    $saved[$key] = [Environment]::GetEnvironmentVariable($key)
    [Environment]::SetEnvironmentVariable($key, $base[$key])
  }
  try {
    if ($ThroughIex) {
      $output = & $shell -NoProfile -Command "Get-Content -Raw -LiteralPath '$script' | Invoke-Expression" 2>&1 | Out-String
    } else {
      $output = & $shell -NoProfile -File $ScriptPath @Arguments 2>&1 | Out-String
    }
    return @{ Code = $LASTEXITCODE; Output = $output }
  } finally {
    foreach ($key in $saved.Keys) { [Environment]::SetEnvironmentVariable($key, $saved[$key]) }
  }
}

try {
  $dir = Join-Path $root 'piped'
  $r = Invoke-Installer @{ REELBOLT_INSTALL_DIR = $dir } @() $true
  Check 'piped to iex with env vars: resolves the latest release and installs' (($r.Code -eq 0) -and (Test-Path (Join-Path $dir 'reelbolt.exe')) -and ($r.Output -match 'reelbolt 9\.9\.9'))

  $dir = Join-Path $root 'pinned'
  $r = Invoke-Installer @{} @('-Version', 'v9.9.9', '-InstallDir', $dir)
  Check '-Version and -InstallDir are honoured and the plan is printed' (($r.Code -eq 0) -and (Test-Path (Join-Path $dir 'reelbolt.exe')) -and ($r.Output -match 'This will:') -and ($r.Output -match 'new terminal|PATH'))

  $dir = Join-Path $root 'envver'
  $r = Invoke-Installer @{ REELBOLT_VERSION = '9.9.9'; REELBOLT_INSTALL_DIR = $dir } @()
  Check 'REELBOLT_VERSION and REELBOLT_INSTALL_DIR are read from the environment' (($r.Code -eq 0) -and (Test-Path (Join-Path $dir 'reelbolt.exe')))

  $dir = Join-Path $root 'nocli'
  $r = Invoke-Installer @{ REELBOLT_RELEASES_API = (Join-Path $root 'listing-nocli.json') } @('-InstallDir', $dir)
  Check 'a listing without a cli release fails and installs nothing' (($r.Code -ne 0) -and -not (Test-Path $dir) -and ($r.Output -match 'no CLI release found'))

  $dir = Join-Path $root 'badver'
  $r = Invoke-Installer @{} @('-Version', '1.0;calc', '-InstallDir', $dir)
  Check 'a version with shell characters is rejected' (($r.Code -ne 0) -and -not (Test-Path $dir) -and ($r.Output -match 'unexpected characters'))

  $dir = Join-Path $root 'nossh'
  $emptyBin = Join-Path $root 'emptybin'
  New-Item -ItemType Directory -Path $emptyBin | Out-Null
  foreach ($tool in 'pwsh', 'dotnet') {
    $found = Get-Command $tool -ErrorAction SilentlyContinue
    if ($found) { New-Item -ItemType SymbolicLink -Path (Join-Path $emptyBin $tool) -Target $found.Source | Out-Null }
  }
  $r = Invoke-Installer @{ PATH = $emptyBin } @('-Version', $version, '-InstallDir', $dir)
  Check 'without ssh-keygen it fails closed and installs nothing' (($r.Code -ne 0) -and -not (Test-Path $dir) -and ($r.Output -match 'ssh-keygen is required'))

  $dir = Join-Path $root 'placeholder'
  $r = Invoke-Installer @{ REELBOLT_TEST_ALLOWED_SIGNERS = '' } @('-Version', $version, '-InstallDir', $dir) $false $placeholderScript
  Check 'the placeholder key fails closed with a clear message' (($r.Code -ne 0) -and -not (Test-Path $dir) -and ($r.Output -match 'no signing key'))

  $dir = Join-Path $root 'optout'
  $r = Invoke-Installer @{ PATH = $emptyBin; REELBOLT_TEST_ALLOWED_SIGNERS = '' } @('-Version', $version, '-InstallDir', $dir, '-InsecureSkipSignature')
  Check '-InsecureSkipSignature installs with a loud warning' (($r.Code -eq 0) -and (Test-Path (Join-Path $dir 'reelbolt.exe')) -and ($r.Output -match 'NOT verified'))

  $dir = Join-Path $root 'optoutenv'
  $r = Invoke-Installer @{ PATH = $emptyBin; REELBOLT_INSECURE_SKIP_SIGNATURE = '1' } @('-Version', $version, '-InstallDir', $dir)
  Check 'REELBOLT_INSECURE_SKIP_SIGNATURE=1 is the same opt-out' (($r.Code -eq 0) -and (Test-Path (Join-Path $dir 'reelbolt.exe')) -and ($r.Output -match 'NOT verified'))

  Sign-Sums 'other'
  $dir = Join-Path $root 'wrongkey'
  $r = Invoke-Installer @{} @('-Version', $version, '-InstallDir', $dir)
  Check 'a signature from another key fails and installs nothing' (($r.Code -ne 0) -and -not (Test-Path $dir) -and ($r.Output -match 'does not verify'))
  Sign-Sums 'release'

  Move-Item (Join-Path $release 'SHA256SUMS.sig') (Join-Path $root 'sig.keep')
  $dir = Join-Path $root 'nosig'
  $r = Invoke-Installer @{} @('-Version', $version, '-InstallDir', $dir)
  Check 'a missing SHA256SUMS.sig fails closed and installs nothing' (($r.Code -ne 0) -and -not (Test-Path $dir) -and ($r.Output -match 'not found'))
  Move-Item (Join-Path $root 'sig.keep') (Join-Path $release 'SHA256SUMS.sig')

  $keep = Get-Content -Raw (Join-Path $release 'SHA256SUMS')
  Set-Content -Path (Join-Path $release 'SHA256SUMS') -Value ('0' * 64 + "  $archive")
  $dir = Join-Path $root 'tampered-sums'
  $r = Invoke-Installer @{} @('-Version', $version, '-InstallDir', $dir)
  Check 'a tampered SHA256SUMS fails the signature and installs nothing' (($r.Code -ne 0) -and -not (Test-Path $dir) -and ($r.Output -match 'does not verify'))

  $dir = Join-Path $root 'badsum'
  Sign-Sums 'release'
  $r = Invoke-Installer @{} @('-Version', $version, '-InstallDir', $dir)
  Check 'a validly signed bad checksum fails and installs nothing' (($r.Code -ne 0) -and -not (Test-Path $dir) -and ($r.Output -match 'checksum mismatch'))

  Set-Content -Path (Join-Path $release 'SHA256SUMS') -Value ''
  Sign-Sums 'release'
  $dir = Join-Path $root 'unlisted'
  $r = Invoke-Installer @{} @('-Version', $version, '-InstallDir', $dir)
  Check 'an archive missing from a signed SHA256SUMS installs nothing' (($r.Code -ne 0) -and -not (Test-Path $dir) -and ($r.Output -match 'not listed'))
  Set-Content -Path (Join-Path $release 'SHA256SUMS') -Value $keep -NoNewline
  Sign-Sums 'release'

  $ast = [System.Management.Automation.Language.Parser]::ParseFile($script, [ref]$null, [ref]$null)
  $fn = $ast.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'Get-DownloadFailure' }, $true)
  Invoke-Expression $fn.Extent.Text
  $notFound = [pscustomobject]@{ Exception = [pscustomobject]@{ Message = 'x'; Response = [pscustomobject]@{ StatusCode = 404 } } }
  $serverError = [pscustomobject]@{ Exception = [pscustomobject]@{ Message = 'x'; Response = [pscustomobject]@{ StatusCode = 500 } } }
  $noResponse = [pscustomobject]@{ Exception = [pscustomobject]@{ Message = 'timed out'; Response = $null } }
  $m404 = Get-DownloadFailure 'https://h/a' $notFound
  $m500 = Get-DownloadFailure 'https://h/a' $serverError
  $mnone = Get-DownloadFailure 'https://h/a' $noResponse
  Check 'a 404 and a 500 are told apart in the download error' (($m404 -match 'not found \(HTTP 404\)') -and ($m500 -match 'HTTP 500') -and ($m500 -notmatch 'not found') -and ($mnone -match 'timed out'))

  $dir = Join-Path $root 'missing'
  $r = Invoke-Installer @{} @('-Version', '1.2.3', '-InstallDir', $dir)
  Check 'a release without the archive installs nothing' (($r.Code -ne 0) -and -not (Test-Path $dir))
} finally {
  Remove-Item -Recurse -Force -LiteralPath $root -ErrorAction SilentlyContinue
}

if ($failures -ne 0) { exit 1 }
exit 0
