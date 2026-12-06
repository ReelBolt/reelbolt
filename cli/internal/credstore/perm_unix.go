//go:build !windows

package credstore

import (
	"errors"
	"os"
	"syscall"
)

func ownedByCurrentUser(info os.FileInfo) bool {
	stat, ok := info.Sys().(*syscall.Stat_t)
	return ok && int(stat.Uid) == os.Geteuid()
}

func checkFile(info os.FileInfo) error {
	if !ownedByCurrentUser(info) {
		return errors.New("is not owned by the current user")
	}
	if info.Mode().Perm()&0o077 != 0 {
		return errors.New("is readable by other users; run chmod 600 on it")
	}
	return nil
}

func checkDirectory(info os.FileInfo) error {
	if !ownedByCurrentUser(info) {
		return errors.New("is not owned by the current user")
	}
	if info.Mode().Perm()&0o077 != 0 {
		return errors.New("is accessible by other users; run chmod 700 on it")
	}
	return nil
}

func restrictFile(file *os.File, _ string) error {
	return file.Chmod(0o600)
}
