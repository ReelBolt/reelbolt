//go:build unix

package payload

import (
	"errors"
	"os"

	"golang.org/x/sys/unix"

	"github.com/ReelBolt/reelbolt/cli/internal/exitcode"
)

func openConfined(root string, parts []string) (*os.File, error) {
	dirFd, err := unix.Open(root, unix.O_RDONLY|unix.O_DIRECTORY|unix.O_CLOEXEC, 0)
	if err != nil {
		return nil, refuse(CodeRootOutside, "the payload root cannot be opened")
	}
	for i, part := range parts {
		last := i == len(parts)-1
		flags := unix.O_RDONLY | unix.O_NOFOLLOW | unix.O_CLOEXEC | unix.O_NONBLOCK
		if !last {
			flags |= unix.O_DIRECTORY
		}
		next, err := unix.Openat(dirFd, part, flags, 0)
		if err != nil {
			mapped := mapOpenError(dirFd, part, err)
			unix.Close(dirFd)
			return nil, mapped
		}
		if onDiskNameDenied(dirFd, next) {
			unix.Close(dirFd)
			unix.Close(next)
			return nil, refuse(CodeCredential, "the payload path points into a credential store")
		}
		if !last {
			unix.Close(dirFd)
			dirFd = next
			continue
		}
		unix.Close(dirFd)
		var st unix.Stat_t
		if err := unix.Fstat(next, &st); err != nil {
			unix.Close(next)
			return nil, exitcode.Wrap(exitcode.Unexpected, "PAYLOAD_READ_FAILED", errors.New("the payload file could not be inspected"))
		}
		if st.Mode&unix.S_IFMT != unix.S_IFREG {
			unix.Close(next)
			return nil, refuse(CodeNotRegular, "the payload path is not a regular file")
		}
		return os.NewFile(uintptr(next), "payload"), nil
	}
	unix.Close(dirFd)
	return nil, refuse(CodeOutsideRoot, "the payload path names no file")
}

func mapOpenError(dirFd int, name string, err error) error {
	var st unix.Stat_t
	if statErr := unix.Fstatat(dirFd, name, &st, unix.AT_SYMLINK_NOFOLLOW); statErr == nil && st.Mode&unix.S_IFMT == unix.S_IFLNK {
		return refuse(CodeSymlink, "symlinks are refused in payload paths")
	}
	switch {
	case errors.Is(err, unix.ELOOP):
		return refuse(CodeSymlink, "symlinks are refused in payload paths")
	case errors.Is(err, unix.ENOTDIR):
		return refuse(CodeNotRegular, "a payload path component is not a directory")
	case errors.Is(err, unix.ENOENT):
		return refuse(CodeNotFound, "the payload file does not exist")
	case errors.Is(err, unix.EACCES), errors.Is(err, unix.EPERM):
		return refuse(CodeOutsideRoot, "the payload file is not accessible")
	}
	return exitcode.Wrap(exitcode.Unexpected, "PAYLOAD_READ_FAILED", errors.New("the payload file could not be opened"))
}
