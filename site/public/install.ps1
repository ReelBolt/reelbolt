param(
  [string]$Version = $env:REELBOLT_VERSION,
  [string]$InstallDir = $env:REELBOLT_INSTALL_DIR,
  [switch]$InsecureSkipSignature,
  [switch]$NoModifyPath
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$Repo = 'ReelBolt/reelbolt'
$Signer = 'release@reelbolt.ai'
$Namespace = 'reelbolt-release'
$PublicKey = 'release@reelbolt.ai namespaces="reelbolt-release" ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIPm+Wac8Fj6ql5JxU6jqFuR1qJgh9X8HjU13UCo1Neci'
$ReleasesApi = if ($env:REELBOLT_RELEASES_API) { $env:REELBOLT_RELEASES_API } else { "https://api.github.com/repos/$Repo/releases?per_page=100" }
$ReleaseBase = $env:REELBOLT_RELEASE_BASE
if ($env:REELBOLT_INSECURE_SKIP_SIGNATURE -eq '1') { $InsecureSkipSignature = [switch]::new($true) }
if ($env:REELBOLT_NO_MODIFY_PATH -eq '1') { $NoModifyPath = [switch]::new($true) }

try {
  [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
} catch {
  Write-Verbose 'could not set TLS 1.2'
}

function Test-Remote([string]$Location) {
  return $Location -match '^https?://'
}

function Get-DownloadFailure([string]$Location, $ErrorRecord) {
  $status = $null
  try { $status = [int]$ErrorRecord.Exception.Response.StatusCode } catch { $status = $null }
  if ($status -eq 404) { return "not found (HTTP 404): $Location" }
  if ($status) { return "download failed (HTTP $status): $Location" }
  return "download failed: $Location ($($ErrorRecord.Exception.Message))"
}

function Invoke-Download([string]$Location, [string]$Path) {
  if ($Location -notmatch '^https://') { throw "refusing to download over plain http: $Location" }
  try {
    if ($Path) {
      Invoke-WebRequest -UseBasicParsing -Uri $Location -OutFile $Path
    } else {
      return (Invoke-WebRequest -UseBasicParsing -Uri $Location).Content
    }
  } catch {
    throw (Get-DownloadFailure $Location $_)
  }
}

function Get-Text([string]$Location) {
  if (Test-Remote $Location) { return Invoke-Download $Location '' }
  if (-not (Test-Path -LiteralPath $Location -PathType Leaf)) { throw "not found: $Location" }
  return [System.IO.File]::ReadAllText($Location)
}

function Save-File([string]$Location, [string]$Path) {
  if (Test-Remote $Location) {
    Invoke-Download $Location $Path | Out-Null
    return
  }
  if (-not (Test-Path -LiteralPath $Location -PathType Leaf)) { throw "not found: $Location" }
  Copy-Item -LiteralPath $Location -Destination $Path
}

function Join-Location([string]$Base, [string]$Name) {
  if (Test-Remote $Base) { return "$($Base.TrimEnd('/'))/$Name" }
  return Join-Path $Base $Name
}

$archKind = if ($env:PROCESSOR_ARCHITEW6432) { $env:PROCESSOR_ARCHITEW6432 } else { $env:PROCESSOR_ARCHITECTURE }
if ($archKind -and $archKind -notin @('AMD64', 'ARM64')) {
  throw "unsupported architecture $archKind; reelbolt is built for 64-bit Windows"
}

if (-not $Version) {
  $listing = Get-Text $ReleasesApi
  $match = [regex]::Match($listing, '"tag_name"\s*:\s*"cli/v([^"]+)"')
  if (-not $match.Success) { throw 'no CLI release found; pass -Version X.Y.Z' }
  $Version = $match.Groups[1].Value
}
$Version = $Version -replace '^v', ''
if ($Version -notmatch '^[0-9A-Za-z.+-]+$') { throw "version '$Version' has unexpected characters" }

if (-not $InstallDir) {
  if (-not $env:LOCALAPPDATA) { throw 'LOCALAPPDATA is not set; pass -InstallDir' }
  $InstallDir = Join-Path $env:LOCALAPPDATA 'Programs\reelbolt'
}

$tag = "cli/v$Version"
if (-not $ReleaseBase) { $ReleaseBase = "https://github.com/$Repo/releases/download/$tag" }
$archive = "reelbolt_${Version}_windows_amd64.zip"

Write-Host "reelbolt $Version (windows/amd64)"
Write-Host 'This will:'
Write-Host "  1. download SHA256SUMS and SHA256SUMS.sig from $ReleaseBase"
Write-Host '  2. verify the signature of SHA256SUMS with ssh-keygen against the pinned release key'
Write-Host "  3. download $archive and check its SHA-256 against SHA256SUMS"
Write-Host "  4. install reelbolt.exe into $InstallDir and add it to your user PATH"

$work = Join-Path ([System.IO.Path]::GetTempPath()) ("reelbolt-" + [System.Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
try {
  $sumsPath = Join-Path $work 'SHA256SUMS'
  Save-File (Join-Location $ReleaseBase 'SHA256SUMS') $sumsPath

  $sigPath = Join-Path $work 'SHA256SUMS.sig'

  if ($InsecureSkipSignature) {
    Write-Warning 'InsecureSkipSignature is set. The signature was NOT verified; only the SHA-256 was checked.'
  } else {
    Save-File (Join-Location $ReleaseBase 'SHA256SUMS.sig') $sigPath
    $allowedPath = Join-Path $work 'allowed_signers'
    $keyLine = $PublicKey
    if ((-not (Test-Remote $ReleaseBase)) -and $env:REELBOLT_TEST_ALLOWED_SIGNERS) {
      $keyLine = [System.IO.File]::ReadAllText($env:REELBOLT_TEST_ALLOWED_SIGNERS).Trim()
    }
    if (($keyLine -notmatch 'ssh-ed25519 ') -or ($keyLine -match 'PLACEHOLDER_REPLACE_WITH_RELEASE_PUBLIC_KEY')) {
      throw 'this build of the installer has no signing key; nothing was installed'
    }
    $sshKeygen = Get-Command ssh-keygen -ErrorAction SilentlyContinue
    if (-not $sshKeygen) { throw 'ssh-keygen is required to verify the release signature (Windows 10 and later: Settings, Optional features, OpenSSH Client); nothing was installed' }
    [System.IO.File]::WriteAllText($allowedPath, $keyLine + "`n")
    $startInfo = New-Object System.Diagnostics.ProcessStartInfo
    $startInfo.FileName = $sshKeygen.Source
    $startInfo.Arguments = "-Y verify -f `"$allowedPath`" -I $Signer -n $Namespace -s `"$sigPath`""
    $startInfo.UseShellExecute = $false
    $startInfo.RedirectStandardInput = $true
    $startInfo.RedirectStandardOutput = $true
    $startInfo.RedirectStandardError = $true
    $verify = [System.Diagnostics.Process]::Start($startInfo)
    $sumsBytes = [System.IO.File]::ReadAllBytes($sumsPath)
    $verify.StandardInput.BaseStream.Write($sumsBytes, 0, $sumsBytes.Length)
    $verify.StandardInput.Close()
    $verify.StandardOutput.ReadToEnd() | Out-Null
    $verify.StandardError.ReadToEnd() | Out-Null
    $verify.WaitForExit()
    if ($verify.ExitCode -ne 0) { throw 'the signature of SHA256SUMS does not verify; nothing was installed' }
    Write-Host 'Signature verified.'
  }

  $zipPath = Join-Path $work $archive
  Save-File (Join-Location $ReleaseBase $archive) $zipPath

  $expected = $null
  foreach ($line in [System.IO.File]::ReadAllLines($sumsPath)) {
    $parts = $line.Trim() -split '\s+', 2
    if ($parts.Count -eq 2 -and ($parts[1].TrimStart('*') -ceq $archive)) { $expected = $parts[0]; break }
  }
  if (-not $expected) { throw "$archive is not listed in SHA256SUMS; nothing was installed" }
  $actual = (Get-FileHash -Algorithm SHA256 -LiteralPath $zipPath).Hash
  if ($expected.ToLowerInvariant() -ne $actual.ToLowerInvariant()) {
    throw "checksum mismatch for $archive; nothing was installed"
  }

  $unpack = Join-Path $work 'unpack'
  Expand-Archive -LiteralPath $zipPath -DestinationPath $unpack
  $exe = Join-Path $unpack 'reelbolt.exe'
  if (-not (Test-Path -LiteralPath $exe)) { throw 'archive does not contain reelbolt.exe; nothing was installed' }

  New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
  $staged = Join-Path $InstallDir 'reelbolt.exe.new'
  Copy-Item -LiteralPath $exe -Destination $staged -Force
  Move-Item -LiteralPath $staged -Destination (Join-Path $InstallDir 'reelbolt.exe') -Force
} finally {
  Remove-Item -Recurse -Force -LiteralPath $work -ErrorAction SilentlyContinue
}

Write-Host "Installed $(Join-Path $InstallDir 'reelbolt.exe')"

if (-not $NoModifyPath) {
  $normalized = $InstallDir.TrimEnd('\')
  $userPath = [Environment]::GetEnvironmentVariable('Path', 'User')
  $entries = @()
  if ($userPath) { $entries = $userPath -split ';' | Where-Object { $_ } }
  $present = $entries | Where-Object { $_.TrimEnd('\') -ieq $normalized }
  if (-not $present) {
    $updated = (@($entries) + $InstallDir) -join ';'
    [Environment]::SetEnvironmentVariable('Path', $updated, 'User')
    Write-Host "Added $InstallDir to your user PATH."
  }
  Write-Host 'Open a new terminal, then run: reelbolt version'
} else {
  Write-Host "Add $InstallDir to your PATH to run it."
}
