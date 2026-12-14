package daemon

import (
	"context"
	"errors"
	"os"
	"path/filepath"
	"strings"
	"testing"
)

func installDir(t *testing.T, files ...string) string {
	t.Helper()
	dir, err := filepath.EvalSymlinks(t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	for _, f := range files {
		if err := os.WriteFile(filepath.Join(dir, f), []byte("x"), 0o700); err != nil {
			t.Fatal(err)
		}
	}
	return dir
}

func TestMediaToolsInAPackagedInstallAreTheOnesBesideTheRunner(t *testing.T) {
	for goos, suffix := range map[string]string{"linux": "", "windows": ".exe"} {
		dir := installDir(t, "THIRD_PARTY_NOTICES.md", "ffmpeg"+suffix, "ffprobe"+suffix)

		got, err := resolveMediaTools(filepath.Join(dir, "reelbolt-runner"+suffix), goos)

		want := MediaTools{FFmpeg: filepath.Join(dir, "ffmpeg"+suffix), FFprobe: filepath.Join(dir, "ffprobe"+suffix)}
		if err != nil || got != want {
			t.Fatalf("%s: got %+v, %v; want %+v", goos, got, err, want)
		}
	}
}

func TestMediaToolsMissingFromAPackagedInstallAreRefusedByName(t *testing.T) {
	cases := map[string][]string{
		CodePackagedFFmpegMissing:  {"THIRD_PARTY_NOTICES.md", "ffprobe"},
		CodePackagedFFprobeMissing: {"ffmpeg"},
	}
	for code, files := range cases {
		dir := installDir(t, files...)

		_, err := resolveMediaTools(filepath.Join(dir, "reelbolt-runner"), "linux")

		if !errors.Is(err, ErrPackagedMediaToolMissing) || !strings.HasPrefix(err.Error(), code+":") {
			t.Fatalf("got %v; want %s", err, code)
		}
	}
}

func TestMediaToolsOutsideAPackagedInstallComeFromThePath(t *testing.T) {
	got, err := resolveMediaTools(filepath.Join(installDir(t), "reelbolt-runner"), "linux")

	if err != nil || got != (MediaTools{FFmpeg: "ffmpeg", FFprobe: "ffprobe"}) {
		t.Fatalf("got %+v, %v", got, err)
	}
}

func TestProbeRefusesAPackagedInstallWithoutItsMediaTools(t *testing.T) {
	dir := installDir(t, "THIRD_PARTY_NOTICES.md")
	prober := &SystemProber{Executable: filepath.Join(dir, "reelbolt-runner")}

	_, err := prober.Probe(context.Background(), ProbeRequest{ContainerCLI: "none-such"})

	if !errors.Is(err, ErrPackagedMediaToolMissing) {
		t.Fatalf("got %v", err)
	}
}
