package update

import (
	"os"
	"testing"
)

func TestSkipAuthenticodeDecision(t *testing.T) {
	cases := []struct {
		name     string
		policy   string
		release  bool
		goos     string
		format   string
		wantSkip bool
	}{
		{"default strict on an exe", "", true, OSWindows, FormatExe, false},
		{"default strict on an msi in a dev build", "", false, OSWindows, FormatMSI, false},
		{"unsigned policy skips an exe in a release build", PolicyUnsignedRelease, true, OSWindows, FormatExe, true},
		{"unsigned policy skips an msi in a release build", PolicyUnsignedRelease, true, OSWindows, FormatMSI, true},
		{"unsigned policy is ignored without the release tag", PolicyUnsignedRelease, false, OSWindows, FormatExe, false},
		{"an unknown policy is strict", "unsigned", true, OSWindows, FormatExe, false},
		{"a differently cased policy is strict", "Unsigned-Release", true, OSWindows, FormatExe, false},
		{"unsigned policy never skips on another platform", PolicyUnsignedRelease, true, OSLinux, FormatExe, false},
		{"unsigned policy does not touch other formats", PolicyUnsignedRelease, true, OSWindows, FormatTarGz, false},
	}
	for _, c := range cases {
		t.Run(c.name, func(t *testing.T) {
			if got := skipAuthenticode(c.policy, c.release, c.goos, c.format); got != c.wantSkip {
				t.Fatalf("skipAuthenticode = %v, want %v", got, c.wantSkip)
			}
		})
	}
}

func TestDefaultBuildIsStrict(t *testing.T) {
	if authenticodePolicy != "" {
		t.Fatalf("the default policy is %q, want strict", authenticodePolicy)
	}
	if AuthenticodeSkipped() {
		t.Fatal("a default build reports the Authenticode check as skipped")
	}
	if got := AuthenticodeStatus(); got != "authenticode: required" {
		t.Fatalf("status = %q", got)
	}
}

func TestStatusNamesTheSkipWhenActive(t *testing.T) {
	if !releaseBuild {
		t.Skip("the skip only exists in a release build")
	}
	old := authenticodePolicy
	t.Cleanup(func() { authenticodePolicy = old })
	authenticodePolicy = PolicyUnsignedRelease
	if got := AuthenticodeStatus(); got != AuthenticodeSkippedNotice {
		t.Fatalf("status = %q, want the visible skip notice", got)
	}
}

func TestUnsignedPolicyStillRefusesATamperedArtifact(t *testing.T) {
	old := authenticodePolicy
	t.Cleanup(func() { authenticodePolicy = old })
	authenticodePolicy = PolicyUnsignedRelease
	dir := t.TempDir()
	target := writeFakeBinary(t, dir, "reelbolt-runner", "OLD BINARY")
	rel := newTestRelease(t, releaseOptions{})
	up := newUpdaterFor(t, rel, target, nil)
	up.Platform.GOOS = OSWindows
	d := decisionFor(rel)
	d.Artifact.Format = FormatExe
	staged := dir + "/staged.exe"
	writeStaged(t, staged, "EVIL")
	if _, err := up.Apply(t.Context(), staged, d); err == nil {
		t.Fatal("a tampered artifact was accepted under the unsigned policy")
	}
}

func writeStaged(t *testing.T, path, content string) {
	t.Helper()
	if err := os.WriteFile(path, []byte(content), 0o600); err != nil {
		t.Fatal(err)
	}
}
