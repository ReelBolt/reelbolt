//go:build windows

package payload

import (
	"os"
	"os/exec"
	"path/filepath"
	"testing"
)

func TestResolveRefusesJunctionChain(t *testing.T) {
	repo, root := newRepo(t)
	target := filepath.Join(repo, "elsewhere")
	if err := os.Mkdir(target, 0o755); err != nil {
		t.Fatal(err)
	}
	write(t, filepath.Join(target, "a.json"), "{}")
	first := filepath.Join(root, "first")
	second := filepath.Join(root, "second")
	if out, err := exec.Command("cmd", "/c", "mklink", "/J", second, target).CombinedOutput(); err != nil {
		t.Fatalf("mklink: %v %s", err, out)
	}
	if out, err := exec.Command("cmd", "/c", "mklink", "/J", first, second).CombinedOutput(); err != nil {
		t.Fatalf("mklink: %v %s", err, out)
	}
	if _, err := Resolve(root, "first/a.json"); codeOf(err) != CodeSymlink {
		t.Fatalf("got %v", err)
	}
}
