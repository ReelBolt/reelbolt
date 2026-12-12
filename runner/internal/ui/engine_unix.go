//go:build !windows

package ui

import (
	"io"
	"os"
	"path/filepath"
	"strconv"
	"syscall"
)

func pidAlive(pid int) bool {
	p, err := os.FindProcess(pid)
	if err != nil {
		return false
	}
	return p.Signal(syscall.Signal(0)) == nil
}

func interrupt(p *os.Process) { _ = p.Signal(syscall.SIGTERM) }

const maxHandshakeBytes = 64 << 10

func readTrustedHandshake(path string) ([]byte, bool) {
	fd, err := syscall.Open(path, syscall.O_RDONLY|syscall.O_NOFOLLOW|syscall.O_NONBLOCK|syscall.O_CLOEXEC, 0)
	if err != nil {
		return nil, false
	}
	f := os.NewFile(uintptr(fd), path)
	defer f.Close()
	info, err := f.Stat()
	if err != nil || !info.Mode().IsRegular() || info.Mode().Perm() != 0o600 {
		return nil, false
	}
	st, ok := info.Sys().(*syscall.Stat_t)
	if !ok || int(st.Uid) != os.Getuid() {
		return nil, false
	}
	raw, err := io.ReadAll(io.LimitReader(f, maxHandshakeBytes))
	return raw, err == nil
}

func pidRunsBinary(pid int, enginePath string) bool {
	if enginePath == "" {
		return false
	}
	proc := "/proc/" + strconv.Itoa(pid)
	info, err := os.Stat(proc)
	if err != nil {
		return false
	}
	st, ok := info.Sys().(*syscall.Stat_t)
	if !ok || int(st.Uid) != os.Getuid() {
		return false
	}
	exe, err := os.Readlink(proc + "/exe")
	if err != nil {
		return false
	}
	got, err := filepath.EvalSymlinks(exe)
	if err != nil {
		return false
	}
	want, err := filepath.EvalSymlinks(enginePath)
	if err != nil {
		return false
	}
	return filepath.Clean(got) == filepath.Clean(want)
}
