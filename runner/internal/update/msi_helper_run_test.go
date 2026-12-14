package update

import (
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"strings"
	"testing"
)

const helperStubs = `
function Add-Event([string]$line) { Add-Content -LiteralPath $env:FAKE_EVENTS -Value $line -Encoding UTF8 }
$global:fakeGone = $false
function Wait-Process { [CmdletBinding()] param($Id, $Timeout) }
function Get-Process {
  [CmdletBinding()] param()
  if (-not $global:fakeGone) {
    [pscustomobject]@{ Id = 4242; Path = ([System.IO.Path]::GetFullPath($env:FAKE_INSTALL) + [char]92 + 'reelbolt-runner-desktop.exe') }
  }
}
function Get-CimInstance {
  param($ClassName, $Filter)
  [pscustomobject]@{ CommandLine = '"reelbolt-runner-desktop.exe" --background' }
}
function Stop-Process {
  [CmdletBinding()] param($Id, [switch]$Force)
  $global:fakeGone = $true
  Add-Event "stop $Id"
}
function Start-Process {
  param([string]$FilePath, $ArgumentList, [string]$WorkingDirectory, [switch]$Wait, [switch]$PassThru)
  if ($FilePath -eq 'msiexec.exe') {
    Add-Event "msiexec $($ArgumentList -join ' ')"
    return [pscustomobject]@{ ExitCode = [int]$env:FAKE_MSI_EXIT }
  }
  Add-Event "start $(Split-Path -Leaf $FilePath) $ArgumentList"
}
`

func powerShell(t *testing.T) string {
	t.Helper()
	name := "pwsh"
	if runtime.GOOS == "windows" {
		name = "powershell.exe"
	}
	path, err := exec.LookPath(name)
	if err != nil {
		t.Skipf("%s is not installed", name)
	}
	return path
}

func TestMSIHelperRunsToTheEnd(t *testing.T) {
	shell := powerShell(t)
	for _, c := range []struct {
		name, activity, msiExit, result string
		installs, keepsAttempt          bool
	}{
		{name: "idle sibling", activity: "idle", msiExit: "0", result: "0", installs: true, keepsAttempt: true},
		{name: "installer failure", activity: "idle", msiExit: "1603", result: "1603", installs: true, keepsAttempt: true},
		{name: "busy sibling", activity: "busy", msiExit: "0", result: "deferred"},
	} {
		t.Run(c.name, func(t *testing.T) {
			root := filepath.Join(t.TempDir(), "Zoé O’Brien")
			h := msiHelper{
				PID:         999999,
				MSI:         filepath.Join(root, "update", "setup.msi"),
				InstallDir:  filepath.Join(root, "Runner"),
				LogFile:     filepath.Join(root, "update", "setup.msi.log"),
				ResultFile:  filepath.Join(root, "update", "msi-result.txt"),
				ActivityDir: filepath.Join(root, "update", "activity"),
				AttemptFile: filepath.Join(root, "update", "attempt.json"),
			}
			for _, dir := range []string{h.InstallDir, h.ActivityDir} {
				if err := os.MkdirAll(dir, 0o700); err != nil {
					t.Fatal(err)
				}
			}
			events := filepath.Join(root, "events.txt")
			script := filepath.Join(root, "install.ps1")
			stubs := filepath.Join(root, "stubs.ps1")
			for path, body := range map[string][]byte{
				script:                               h.file(),
				stubs:                                []byte(utf8BOM + helperStubs),
				filepath.Join(h.ActivityDir, "4242"): []byte(c.activity),
				h.AttemptFile:                        []byte("{}"),
				filepath.Join(h.InstallDir, "reelbolt-runner-desktop.exe"): []byte("desktop"),
			} {
				if err := os.WriteFile(path, body, 0o600); err != nil {
					t.Fatal(err)
				}
			}
			cmd := exec.CommandContext(t.Context(), shell, "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command",
				". "+psQuote(stubs)+"; . "+psQuote(script))
			cmd.Env = append(os.Environ(), "FAKE_EVENTS="+events, "FAKE_INSTALL="+h.InstallDir, "FAKE_MSI_EXIT="+c.msiExit)
			if out, err := cmd.CombinedOutput(); err != nil {
				t.Fatalf("%v: %s", err, out)
			}

			result, err := os.ReadFile(h.ResultFile)
			if err != nil {
				t.Fatal(err)
			}
			if got := strings.TrimSpace(string(result)); got != c.result {
				t.Fatalf("result %q, want %q", got, c.result)
			}
			raw, _ := os.ReadFile(events)
			log := string(raw)
			if got := strings.Contains(log, "msiexec /i"); got != c.installs {
				t.Fatalf("installer ran: %v\n%s", got, log)
			}
			if c.installs && !strings.Contains(log, "start reelbolt-runner-desktop.exe --background") {
				t.Fatalf("the stopped app was not started again\n%s", log)
			}
			if _, err := os.Stat(h.AttemptFile); (err == nil) != c.keepsAttempt {
				t.Fatalf("attempt file kept: %v", err == nil)
			}
			if _, err := os.Stat(script); err == nil {
				t.Fatal("the helper did not remove itself")
			}
		})
	}
}
