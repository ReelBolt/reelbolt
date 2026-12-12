package update

import (
	"context"
	"errors"
	"fmt"
	"os"
	"strings"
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

func underUnsignedPolicy(t *testing.T) {
	t.Helper()
	old := authenticodePolicy
	t.Cleanup(func() { authenticodePolicy = old })
	authenticodePolicy = PolicyUnsignedRelease
}

func TestReleaseBuildWithUnsignedPolicyTakesTheSkipPath(t *testing.T) {
	if !releaseBuild {
		t.Skip("the skip only exists in a release build")
	}
	skipOnWindows(t)
	underUnsignedPolicy(t)
	dir := t.TempDir()
	target := writeFakeBinary(t, dir, "reelbolt-runner", "v0.0.1")
	rel := newTestRelease(t, releaseOptions{})
	var logs []string
	up := newUpdaterFor(t, rel, target, nil)
	up.Platform.GOOS = OSWindows
	up.Log = func(f string, a ...any) { logs = append(logs, fmt.Sprintf(f, a...)) }
	d := decisionFor(rel)
	d.Artifact.OS = OSWindows
	d.Artifact.Format = FormatExe
	staged := dir + "/staged.exe"
	writeStaged(t, staged, string(rel.Artifact))
	out, err := up.Apply(context.Background(), staged, d)
	if err != nil {
		t.Fatalf("Apply: %v", err)
	}
	if !out.AuthenticodeSkipped {
		t.Fatal("the outcome does not report the Authenticode skip")
	}
	if !strings.Contains(strings.Join(logs, "\n"), AuthenticodeSkippedNotice) {
		t.Fatalf("the skip was not logged: %q", logs)
	}
	if got, _ := os.ReadFile(target); string(got) != string(rel.Artifact) {
		t.Fatalf("the verified artifact was not applied, binary is %q", got)
	}
}

func TestUnsignedPolicyRefusesABadManifestSignature(t *testing.T) {
	underUnsignedPolicy(t)
	_, raw, sig, keys := signedFixture(t)
	_, _, _, otherKeys := signedFixture(t)
	if _, err := VerifyManifest(raw, sig, otherKeys); !errors.Is(err, ErrSignature) {
		t.Fatalf("a manifest signed by a foreign key produced %v, want ErrSignature", err)
	}
	tampered := append([]byte(nil), raw...)
	tampered[10] = '9'
	if _, err := VerifyManifest(tampered, sig, keys); !errors.Is(err, ErrSignature) {
		t.Fatalf("a tampered manifest produced %v, want ErrSignature", err)
	}
}

func TestUnsignedPolicyRefusesABadSHA256(t *testing.T) {
	underUnsignedPolicy(t)
	rel := newTestRelease(t, releaseOptions{})
	staged := t.TempDir() + "/staged.exe"
	writeStaged(t, staged, "not the signed bytes")
	if err := VerifyArtifactFile(staged, rel.Manifest.Artifacts[0]); !errors.Is(err, ErrDigest) {
		t.Fatalf("an artifact with the wrong SHA-256 produced %v, want ErrDigest", err)
	}
}
