package update

import (
	"bytes"
	"path/filepath"
	"strings"
	"testing"
)

func testHelper() msiHelper {
	return msiHelper{
		PID:         4242,
		MSI:         `C:\Users\Zoé O’Brien\AppData\Local\ReelBolt\update\2.0.0\r.msi`,
		InstallDir:  `C:\Users\Zoé O’Brien\AppData\Local\ReelBolt\Runner`,
		Relaunch:    []string{`C:\Users\Zoé O’Brien\AppData\Local\ReelBolt\Runner\reelbolt-runner.exe`, "run", "--config", `C:\my dir\runner.json`},
		LogFile:     `C:\x\install.log`,
		ResultFile:  `C:\x\msi-result.txt`,
		ActivityDir: `C:\x\activity`,
		AttemptFile: `C:\x\attempt.json`,
	}
}

func TestMSIHelperStopsOnlyIdleSiblingsOneByOne(t *testing.T) {
	s := testHelper().script()
	idle := strings.Index(s, "if (-not (Test-Idle $proc.Id)) { $busy = $true; break }")
	stop := strings.Index(s, "Stop-Process -Id $proc.Id")
	install := strings.Index(s, "'msiexec.exe'")
	restart := strings.Index(s, "foreach ($r in $stopped) { Start-Again $r[0] $r[1] }")
	if idle < 0 || stop < idle || install < stop || restart < install {
		t.Fatalf("order: idle %d stop %d install %d restart %d", idle, stop, install, restart)
	}
	deferBranch := s[strings.Index(s, "if ($busy) {"):strings.Index(s, "} else {\r\n  $p = Start-Process")]
	for _, banned := range []string{"Stop-Process", "msiexec", "Start-Again"} {
		if strings.Contains(deferBranch, banned) {
			t.Errorf("the deferral branch runs %s", banned)
		}
	}
	if !strings.Contains(deferBranch, "Remove-Item -LiteralPath $attemptFile") || !strings.Contains(deferBranch, "'deferred'") {
		t.Error("a deferral does not forget the attempt")
	}
	if strings.Contains(s, "$restart") || strings.Count(s, "$stopped += ") != 1 {
		t.Error("something other than a stopped process is restarted")
	}
	for _, want := range []string{"'/i'", "'/qn'", "'/norestart'", "$waitPid = 4242", "Set-Content -LiteralPath $resultFile -Value $code"} {
		if !strings.Contains(s, want) {
			t.Errorf("the helper lacks %q", want)
		}
	}
	if strings.Contains(s, "exit") {
		t.Error("the helper can leave before relaunching")
	}
}

func TestMSIHelperRelaunchesWithTheOriginalArguments(t *testing.T) {
	s := testHelper().script()
	want := `$relaunchArgs = 'run --config "C:\my dir\runner.json"'`
	if !strings.Contains(s, want) {
		t.Fatalf("missing %q", want)
	}
	h := testHelper()
	h.Relaunch = nil
	if !strings.Contains(h.script(), "$relaunchExe = ''") {
		t.Fatal("a one-shot update relaunches something")
	}
}

func TestPSQuoteDoublesEveryQuoteKind(t *testing.T) {
	got := psQuote("a'b\u2018c\u2019d\u201Ae\u201Bf")
	want := "'a''b\u2018\u2018c\u2019\u2019d\u201A\u201Ae\u201B\u201Bf'"
	if got != want {
		t.Fatalf("got %q", got)
	}
	if !strings.Contains(testHelper().script(), `'C:\Users\Zoé O’’Brien\AppData\Local\ReelBolt\Runner'`) {
		t.Fatal("the profile path is not quoted")
	}
}

func TestMSIHelperFileHasABOM(t *testing.T) {
	b := testHelper().file()
	if !bytes.HasPrefix(b, []byte{0xEF, 0xBB, 0xBF}) || !bytes.Contains(b, []byte("Zoé")) {
		t.Fatalf("starts %x", b[:4])
	}
}

func TestWindowsArgLine(t *testing.T) {
	got := windowsArgLine([]string{"run", "", `a b`, `say "hi"`, `C:\dir\`, `C:\dir with\`})
	want := `run "" "a b" "say \"hi\"" C:\dir\ "C:\dir with\\"`
	if got != want {
		t.Fatalf("got %s", got)
	}
}

func TestRelaunchUsesTheInstallFolderNotTheMovedImage(t *testing.T) {
	root := filepath.Join(t.TempDir(), "runner")
	u := &Updater{
		Install:  Install{Kind: KindDesktopBundle, Root: root},
		Relaunch: []string{filepath.Join(root, bundlePrevDir, "reelbolt-runner-desktop"), "--background"},
	}
	got := u.relaunchCommand()
	if got[0] != filepath.Join(root, "reelbolt-runner-desktop") || got[1] != "--background" {
		t.Fatalf("got %v", got)
	}
}
