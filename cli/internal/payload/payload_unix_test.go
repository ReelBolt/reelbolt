//go:build unix

package payload

import (
	"os"
	"path/filepath"
	"testing"

	"golang.org/x/sys/unix"
)

func TestResolveRefusesSpecialFiles(t *testing.T) {
	_, root := newRepo(t)
	if err := unix.Mkfifo(filepath.Join(root, "pipe"), 0o644); err != nil {
		t.Fatal(err)
	}
	if err := unix.Mknod(filepath.Join(root, "null"), unix.S_IFCHR|0o666, int(unix.Mkdev(1, 3))); err != nil {
		t.Logf("device node not creatable: %v", err)
	}
	for _, name := range []string{"pipe"} {
		if _, err := Resolve(root, name); codeOf(err) != CodeNotRegular {
			t.Fatalf("%s: got %v", name, err)
		}
	}
	if _, err := os.Lstat(filepath.Join(root, "null")); err == nil {
		if _, err := Resolve(root, "null"); codeOf(err) != CodeNotRegular {
			t.Fatalf("device: got %v", err)
		}
	}
}

func TestResolveRefusesDirectorySwappedForSymlink(t *testing.T) {
	repo, root := newRepo(t)
	write(t, filepath.Join(root, "sub", "a.json"), "{}")
	if _, err := Resolve(root, "sub/a.json"); err != nil {
		t.Fatal(err)
	}
	elsewhere := filepath.Join(repo, "elsewhere")
	if err := os.Mkdir(elsewhere, 0o755); err != nil {
		t.Fatal(err)
	}
	write(t, filepath.Join(elsewhere, "a.json"), "{}")
	if err := os.RemoveAll(filepath.Join(root, "sub")); err != nil {
		t.Fatal(err)
	}
	if err := os.Symlink(elsewhere, filepath.Join(root, "sub")); err != nil {
		t.Fatal(err)
	}
	if _, err := Resolve(root, "sub/a.json"); codeOf(err) != CodeSymlink {
		t.Fatalf("got %v", err)
	}
}
