package main

import (
	"bytes"
	"os"
	"path/filepath"
	"strings"
	"testing"

	"github.com/ReelBolt/reelbolt/runner/internal/update"
)

func TestLdflagsStampsTheReleaseDownloadBase(t *testing.T) {
	_, _, stamp := genKey(t, t.TempDir())
	var out, errOut bytes.Buffer
	args := []string{"ldflags", "-version", "1.4.2", "-release", "-current-key", stamp, "-release-download-base", update.GitHubReleaseBase}
	if err := run(args, &out, &errOut); err != nil {
		t.Fatal(err, errOut.String())
	}
	want := "-X " + releaseBaseVar + "=" + update.GitHubReleaseBase
	if !strings.Contains(out.String(), want) {
		t.Fatalf("missing %q in %q", want, out.String())
	}
}

func TestLdflagsRefusesAnotherReleaseDownloadBase(t *testing.T) {
	_, _, stamp := genKey(t, t.TempDir())
	for _, base := range []string{"https://evil.example/ReelBolt/reelbolt/releases/download", "http://127.0.0.1:9/ReelBolt/reelbolt/releases/download"} {
		var out, errOut bytes.Buffer
		args := []string{"ldflags", "-version", "1.4.2", "-release", "-current-key", stamp, "-release-download-base", base}
		if err := run(args, &out, &errOut); err == nil {
			t.Errorf("accepted %s for a release build", base)
		}
	}
}

func writeAssets(t *testing.T, dir string, names ...string) {
	t.Helper()
	for _, n := range names {
		if err := os.WriteFile(filepath.Join(dir, n), []byte("asset "+n), 0o644); err != nil {
			t.Fatal(err)
		}
	}
}

func TestAssembleReleaseBuildsTheManifestFromAssets(t *testing.T) {
	// Given a directory with every release asset
	dir := t.TempDir()
	writeAssets(t, dir,
		"reelbolt-runner-1.4.2-linux-amd64.tar.gz",
		"reelbolt-runner-desktop_1.4.2_linux-amd64.tar.gz",
		"reelbolt-runner-1.4.2-windows-amd64-unsigned.msi",
		"SHA256SUMS")
	out := filepath.Join(t.TempDir(), "manifest.json")
	base := update.GitHubReleaseBase + "/runner/v1.4.2"
	// When the manifest is assembled
	var stdout bytes.Buffer
	err := run([]string{"assemble-release", "-dir", dir, "-version", "1.4.2", "-channel", "stable", "-url-base", base, "-out", out}, &stdout, &stdout)
	if err != nil {
		t.Fatal(err)
	}
	// Then it names each bundle and the MSI under the release URL
	raw, _ := os.ReadFile(out)
	m, err := update.ParseManifest(raw)
	if err != nil {
		t.Fatal(err)
	}
	got := map[string]string{}
	for _, a := range m.Artifacts {
		got[a.Key()] = a.URL
	}
	want := map[string]string{
		"linux/amd64/" + update.FormatDaemonBundle:  base + "/reelbolt-runner-1.4.2-linux-amd64.tar.gz",
		"linux/amd64/" + update.FormatDesktopBundle: base + "/reelbolt-runner-desktop_1.4.2_linux-amd64.tar.gz",
		"windows/amd64/" + update.FormatMSI:         base + "/reelbolt-runner-1.4.2-windows-amd64-unsigned.msi",
	}
	if len(got) != len(want) {
		t.Fatalf("got %v", got)
	}
	for k, v := range want {
		if got[k] != v {
			t.Errorf("%s = %q, want %q", k, got[k], v)
		}
	}
}

func TestAssembleReleaseFailsOnAMissingAsset(t *testing.T) {
	dir := t.TempDir()
	writeAssets(t, dir, "reelbolt-runner-1.4.2-linux-amd64.tar.gz", "reelbolt-runner-1.4.2-windows-amd64.msi")
	var stdout bytes.Buffer
	err := run([]string{"assemble-release", "-dir", dir, "-version", "1.4.2", "-channel", "stable",
		"-url-base", update.GitHubReleaseBase + "/runner/v1.4.2", "-out", filepath.Join(t.TempDir(), "m.json")}, &stdout, &stdout)
	if err == nil || !strings.Contains(err.Error(), update.FormatDesktopBundle) {
		t.Fatalf("got %v", err)
	}
}
