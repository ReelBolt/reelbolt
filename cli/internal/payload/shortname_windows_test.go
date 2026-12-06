//go:build windows

package payload

import (
	"os"
	"path/filepath"
	"testing"

	"golang.org/x/sys/windows"
)

func TestResolveRefusesShortNameIntoCredentialDirectory(t *testing.T) {
	_, root := newRepo(t)
	dir := filepath.Join(root, ".gnupg")
	if err := os.Mkdir(dir, 0o755); err != nil {
		t.Fatal(err)
	}
	write(t, filepath.Join(dir, "a.json"), "{}")
	long, err := windows.UTF16PtrFromString(dir)
	if err != nil {
		t.Fatal(err)
	}
	buf := make([]uint16, 512)
	n, err := windows.GetShortPathName(long, &buf[0], uint32(len(buf)))
	if err != nil || n == 0 {
		t.Skip("8.3 names unavailable")
	}
	short := filepath.Base(windows.UTF16ToString(buf[:n]))
	if _, err := Resolve(root, short+"/a.json"); codeOf(err) != CodeCredential {
		t.Fatalf("got %v", err)
	}
}
