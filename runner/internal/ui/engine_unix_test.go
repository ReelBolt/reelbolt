//go:build !windows

package ui

import (
	"os"
	"path/filepath"
	"syscall"
	"testing"
	"time"
)

func TestPidRunsBinaryFailsClosed(t *testing.T) {
	if _, err := os.Stat("/proc/self/exe"); err != nil {
		t.Skip("needs /proc")
	}
	self, err := os.Executable()
	if err != nil {
		t.Fatal(err)
	}
	if !pidRunsBinary(os.Getpid(), self) {
		t.Fatal("own binary not recognised")
	}
	if pidRunsBinary(os.Getpid(), filepath.Join(t.TempDir(), "other")) {
		t.Fatal("a different path matched")
	}
	if pidRunsBinary(os.Getpid(), "") {
		t.Fatal("empty engine path matched")
	}
	if pidRunsBinary(1<<22+7, self) {
		t.Fatal("missing process matched")
	}
	other := filepath.Join(t.TempDir(), filepath.Base(self))
	if err := os.WriteFile(other, nil, 0o700); err != nil {
		t.Fatal(err)
	}
	if pidRunsBinary(os.Getpid(), other) {
		t.Fatal("same base name in another folder matched")
	}
}

func TestReadTrustedHandshakeRefusals(t *testing.T) {
	dir := t.TempDir()
	good := filepath.Join(dir, "good.json")
	if err := os.WriteFile(good, []byte("{}"), 0o600); err != nil {
		t.Fatal(err)
	}
	if _, ok := readTrustedHandshake(good); !ok {
		t.Fatal("good file refused")
	}
	link := filepath.Join(dir, "link.json")
	if err := os.Symlink(good, link); err != nil {
		t.Fatal(err)
	}
	if _, ok := readTrustedHandshake(link); ok {
		t.Fatal("symlink accepted")
	}
	loose := filepath.Join(dir, "loose.json")
	if err := os.WriteFile(loose, []byte("{}"), 0o644); err != nil {
		t.Fatal(err)
	}
	if _, ok := readTrustedHandshake(loose); ok {
		t.Fatal("loose mode accepted")
	}
	fifo := filepath.Join(dir, "fifo.json")
	if err := syscall.Mkfifo(fifo, 0o600); err != nil {
		t.Fatal(err)
	}
	done := make(chan bool, 1)
	go func() {
		_, ok := readTrustedHandshake(fifo)
		done <- ok
	}()
	select {
	case ok := <-done:
		if ok {
			t.Fatal("fifo accepted")
		}
	case <-time.After(2 * time.Second):
		t.Fatal("reading a fifo blocked")
	}
	if _, ok := readTrustedHandshake(dir); ok {
		t.Fatal("directory accepted")
	}
}
