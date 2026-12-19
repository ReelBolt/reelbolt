package ui

import (
	"os"
	"path/filepath"
	"testing"
)

func TestAutostartCommandPrefersAppImage(t *testing.T) {
	dir := t.TempDir()
	appImage := filepath.Join(dir, "reelbolt-runner.AppImage")
	if err := os.WriteFile(appImage, []byte("appimage"), 0o755); err != nil {
		t.Fatal(err)
	}
	t.Setenv("APPIMAGE", appImage)
	argv, err := AutostartCommand("")
	if err != nil {
		t.Fatalf("AutostartCommand: %v", err)
	}
	if argv[0] != appImage {
		t.Fatalf("the login item points at %q, want the stable AppImage %q", argv[0], appImage)
	}
	if len(argv) != 2 || argv[1] != "--background" {
		t.Fatalf("argv = %v, want [appImage --background]", argv)
	}
}

func TestAutostartCommandIgnoresAMissingAppImage(t *testing.T) {
	missing := filepath.Join(t.TempDir(), "does-not-exist.AppImage")
	t.Setenv("APPIMAGE", missing)
	argv, err := AutostartCommand("")
	if err != nil {
		t.Fatalf("AutostartCommand: %v", err)
	}
	if argv[0] == missing {
		t.Fatal("a missing $APPIMAGE must not become the login item's target")
	}
	if !filepath.IsAbs(argv[0]) {
		t.Fatalf("argv[0] is not absolute: %q", argv[0])
	}
}
