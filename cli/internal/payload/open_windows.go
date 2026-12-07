//go:build windows

package payload

import (
	"errors"
	"os"
	"path/filepath"
	"strings"

	"golang.org/x/sys/windows"

	"github.com/ReelBolt/reelbolt/cli/internal/exitcode"
)

func openNoFollow(path string) (windows.Handle, error) {
	name, err := windows.UTF16PtrFromString(`\\?\` + path)
	if err != nil {
		return 0, err
	}
	return windows.CreateFile(name, windows.GENERIC_READ,
		windows.FILE_SHARE_READ|windows.FILE_SHARE_WRITE|windows.FILE_SHARE_DELETE, nil,
		windows.OPEN_EXISTING, windows.FILE_FLAG_OPEN_REPARSE_POINT|windows.FILE_FLAG_BACKUP_SEMANTICS, 0)
}

func finalPath(h windows.Handle) (string, error) {
	buf := make([]uint16, 32768)
	n, err := windows.GetFinalPathNameByHandle(h, &buf[0], uint32(len(buf)), 0)
	if err != nil {
		return "", err
	}
	long, err := expandLongPath(windows.UTF16ToString(buf[:n]), longPathName)
	if err != nil {
		return "", err
	}
	return normalise(long), nil
}

func longPathName(p string) (string, error) {
	name, err := windows.UTF16PtrFromString(p)
	if err != nil {
		return "", err
	}
	buf := make([]uint16, 32768)
	n, err := windows.GetLongPathName(name, &buf[0], uint32(len(buf)))
	if err != nil {
		return "", err
	}
	if n == 0 || int(n) > len(buf) {
		return "", errLongPath
	}
	return windows.UTF16ToString(buf[:n]), nil
}

func normalise(p string) string {
	return strings.ToLower(filepath.Clean(trimVerbatim(p)))
}

func inspect(h windows.Handle) (windows.ByHandleFileInformation, error) {
	var info windows.ByHandleFileInformation
	err := windows.GetFileInformationByHandle(h, &info)
	return info, err
}

func openConfined(root string, parts []string) (*os.File, error) {
	rootHandle, err := openNoFollow(root)
	if err != nil {
		return nil, refuse(CodeRootOutside, "the payload root cannot be opened")
	}
	rootFinal, err := finalPath(rootHandle)
	windows.CloseHandle(rootHandle)
	if errors.Is(err, errLongPath) {
		return nil, refuse(CodeCredential, "the payload root could not be checked against the credential stores")
	}
	if err != nil {
		return nil, refuse(CodeRootOutside, "the payload root cannot be resolved")
	}
	current := root
	for i, part := range parts {
		current = filepath.Join(current, part)
		last := i == len(parts)-1
		h, err := openNoFollow(current)
		if err != nil {
			return nil, mapOpenError(err)
		}
		info, err := inspect(h)
		if err != nil {
			windows.CloseHandle(h)
			return nil, exitcode.Wrap(exitcode.Unexpected, "PAYLOAD_READ_FAILED", errors.New("the payload file could not be inspected"))
		}
		if info.FileAttributes&windows.FILE_ATTRIBUTE_REPARSE_POINT != 0 {
			windows.CloseHandle(h)
			return nil, refuse(CodeSymlink, "symlinks, junctions and reparse points are refused in payload paths")
		}
		final, err := finalPath(h)
		if errors.Is(err, errLongPath) {
			windows.CloseHandle(h)
			return nil, refuse(CodeCredential, "the payload path could not be checked against the credential stores")
		}
		if err != nil || !(final == rootFinal || strings.HasPrefix(final, rootFinal+string(filepath.Separator))) {
			windows.CloseHandle(h)
			return nil, refuse(CodeOutsideRoot, "the payload path resolves outside the payload root")
		}
		if credentialPathDenied(splitAny(final)) {
			windows.CloseHandle(h)
			return nil, refuse(CodeCredential, "the payload path points into a credential store")
		}
		if !last {
			windows.CloseHandle(h)
			if info.FileAttributes&windows.FILE_ATTRIBUTE_DIRECTORY == 0 {
				return nil, refuse(CodeNotRegular, "a payload path component is not a directory")
			}
			continue
		}
		fileType, _ := windows.GetFileType(h)
		if info.FileAttributes&windows.FILE_ATTRIBUTE_DIRECTORY != 0 || fileType != windows.FILE_TYPE_DISK {
			windows.CloseHandle(h)
			return nil, refuse(CodeNotRegular, "the payload path is not a regular file")
		}
		return os.NewFile(uintptr(h), "payload"), nil
	}
	return nil, refuse(CodeOutsideRoot, "the payload path names no file")
}

func mapOpenError(err error) error {
	switch {
	case errors.Is(err, windows.ERROR_FILE_NOT_FOUND), errors.Is(err, windows.ERROR_PATH_NOT_FOUND):
		return refuse(CodeNotFound, "the payload file does not exist")
	case errors.Is(err, windows.ERROR_ACCESS_DENIED):
		return refuse(CodeOutsideRoot, "the payload file is not accessible")
	}
	return exitcode.Wrap(exitcode.Unexpected, "PAYLOAD_READ_FAILED", errors.New("the payload file could not be opened"))
}
