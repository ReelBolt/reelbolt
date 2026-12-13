package update

import (
	"strconv"
	"strings"
)

// msiHelper is everything the installer helper script is told. Every value is
// written into the script as a single-quoted PowerShell literal.
type msiHelper struct {
	PID         int
	MSI         string
	InstallDir  string
	Relaunch    []string
	LogFile     string
	ResultFile  string
	ActivityDir string
	AttemptFile string
}

// psQuote writes s as a single-quoted PowerShell literal. PowerShell also ends
// such a literal at the typographic single quotes, so those are doubled too.
func psQuote(s string) string {
	var b strings.Builder
	b.WriteByte('\'')
	for _, r := range s {
		switch r {
		case '\'', '\u2018', '\u2019', '\u201A', '\u201B':
			b.WriteRune(r)
		}
		b.WriteRune(r)
	}
	b.WriteByte('\'')
	return b.String()
}

// windowsArgLine joins arguments the way CommandLineToArgvW splits them.
func windowsArgLine(args []string) string {
	out := make([]string, len(args))
	for i, a := range args {
		if a != "" && !strings.ContainsAny(a, " \t\"") {
			out[i] = a
			continue
		}
		var b strings.Builder
		b.WriteByte('"')
		slashes := 0
		for _, r := range a {
			switch r {
			case '\\':
				slashes++
				continue
			case '"':
				b.WriteString(strings.Repeat("\\", slashes*2+1))
			default:
				b.WriteString(strings.Repeat("\\", slashes))
			}
			slashes = 0
			b.WriteRune(r)
		}
		b.WriteString(strings.Repeat("\\", slashes*2))
		b.WriteByte('"')
		out[i] = b.String()
	}
	return strings.Join(out, " ")
}

// utf8BOM makes Windows PowerShell 5.1 read the helper as UTF-8 rather than
// the ANSI code page, so a non-ASCII profile path survives.
const utf8BOM = "\xEF\xBB\xBF"

func (h msiHelper) file() []byte { return []byte(utf8BOM + h.script()) }

// script is the PowerShell the helper runs once this process has exited. It
// stops the other processes started from the install directory one at a time,
// each only after re-reading that it is idle; if one is busy or silent it
// installs nothing, forgets the attempt so a later check retries and records
// "deferred". Otherwise it installs the MSI and records the exit code. Either
// way it starts again exactly the processes it stopped, and the relaunch
// command when there is one.
func (h msiHelper) script() string {
	exe, argLine := "", ""
	if len(h.Relaunch) > 0 {
		exe, argLine = h.Relaunch[0], windowsArgLine(h.Relaunch[1:])
	}
	var b strings.Builder
	w := func(line string) { b.WriteString(line + "\r\n") }
	w("$ErrorActionPreference = 'Continue'")
	w("$waitPid = " + strconv.Itoa(h.PID))
	w("$msi = " + psQuote(h.MSI))
	w("$installDir = " + psQuote(h.InstallDir))
	w("$logFile = " + psQuote(h.LogFile))
	w("$resultFile = " + psQuote(h.ResultFile))
	w("$activityDir = " + psQuote(h.ActivityDir))
	w("$attemptFile = " + psQuote(h.AttemptFile))
	w("$relaunchExe = " + psQuote(exe))
	w("$relaunchArgs = " + psQuote(argLine))
	w("$prefix = [System.IO.Path]::GetFullPath($installDir).TrimEnd('\\') + '\\'")
	w("try { Wait-Process -Id $waitPid -Timeout 600 -ErrorAction SilentlyContinue } catch {}")
	w("function Get-InstallProcesses {")
	w("  Get-Process -ErrorAction SilentlyContinue | Where-Object {")
	w("    $_.Id -ne $PID -and $_.Path -and $_.Path.StartsWith($prefix, [System.StringComparison]::OrdinalIgnoreCase)")
	w("  }")
	w("}")
	w("function Test-Idle([int]$id) {")
	w("  $activity = Join-Path $activityDir ([string]$id)")
	w("  if (-not (Test-Path -LiteralPath $activity)) { return $false }")
	w("  return ([string](Get-Content -LiteralPath $activity -Raw)).Trim() -eq 'idle'")
	w("}")
	w("function Start-Again([string]$exe, [string]$argLine) {")
	w("  if (-not $exe -or -not (Test-Path -LiteralPath $exe)) { return }")
	w("  if ($argLine) {")
	w("    Start-Process -FilePath $exe -ArgumentList $argLine -WorkingDirectory $installDir")
	w("  } else {")
	w("    Start-Process -FilePath $exe -WorkingDirectory $installDir")
	w("  }")
	w("}")
	w("$stopped = @()")
	w("$busy = $false")
	w("for ($round = 0; $round -lt 30 -and -not $busy; $round++) {")
	w("  $running = @(Get-InstallProcesses)")
	w("  if ($running.Count -eq 0) { break }")
	w("  foreach ($proc in $running) {")
	w("    $cmdLine = [string](Get-CimInstance Win32_Process -Filter ('ProcessId=' + $proc.Id)).CommandLine")
	w("    if (-not (Test-Idle $proc.Id)) { $busy = $true; break }")
	w("    $rest = ''")
	w("    if ($cmdLine -match '^\\s*(\"[^\"]*\"|\\S+)\\s*(.*)$') { $rest = $Matches[2].Trim() }")
	w("    $path = $proc.Path")
	w("    Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue")
	w("    try { Wait-Process -Id $proc.Id -Timeout 30 -ErrorAction SilentlyContinue } catch {}")
	w("    if (-not ($path -ieq $relaunchExe -and $rest -eq $relaunchArgs)) { $stopped += ,@($path, $rest) }")
	w("  }")
	w("}")
	w("if (-not $busy -and @(Get-InstallProcesses).Count -gt 0) { $busy = $true }")
	w("if ($busy) {")
	w("  $code = 'deferred'")
	w("  Remove-Item -LiteralPath $attemptFile -Force -ErrorAction SilentlyContinue")
	w("} else {")
	w("  $p = Start-Process -FilePath 'msiexec.exe' -ArgumentList @('/i', ('\"' + $msi + '\"'), '/qn', '/norestart', '/l*v', ('\"' + $logFile + '\"')) -Wait -PassThru")
	w("  $code = $p.ExitCode")
	w("}")
	w("Set-Content -LiteralPath $resultFile -Value $code -Encoding ASCII")
	w("Start-Again $relaunchExe $relaunchArgs")
	w("foreach ($r in $stopped) { Start-Again $r[0] $r[1] }")
	w("Remove-Item -LiteralPath $PSCommandPath -Force -ErrorAction SilentlyContinue")
	return b.String()
}
