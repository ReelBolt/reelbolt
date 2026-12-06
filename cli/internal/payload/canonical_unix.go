//go:build unix

package payload

import (
	"os"

	"golang.org/x/sys/unix"
)

func onDiskNameDenied(dirFd, openedFd int) bool {
	var opened unix.Stat_t
	if err := unix.Fstat(openedFd, &opened); err != nil {
		return true
	}
	listFd, err := unix.Openat(dirFd, ".", unix.O_RDONLY|unix.O_DIRECTORY|unix.O_CLOEXEC, 0)
	if err != nil {
		return true
	}
	dir := os.NewFile(uintptr(listFd), "payload-dir")
	defer dir.Close()
	names, err := dir.Readdirnames(-1)
	if err != nil {
		return true
	}
	for _, name := range names {
		var entry unix.Stat_t
		if err := unix.Fstatat(dirFd, name, &entry, unix.AT_SYMLINK_NOFOLLOW); err != nil {
			continue
		}
		if entry.Dev == opened.Dev && entry.Ino == opened.Ino && isCredentialName(name) {
			return true
		}
	}
	return false
}
