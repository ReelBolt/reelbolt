package engine

import (
	"errors"
	"fmt"
	"io"
	"os"
	"runtime"

	"github.com/ReelBolt/reelbolt/cli/internal/exitcode"
)

func stateInsecure(message string) error {
	return exitcode.New(exitcode.Unavailable, "ENGINE_STATE_INSECURE", message)
}

func checkStateDirInfo(path string, info os.FileInfo) error {
	if info.Mode()&os.ModeSymlink != 0 || !info.IsDir() {
		return stateInsecure(path + " must be a real directory, not a link or a file")
	}
	if runtime.GOOS == "windows" {
		return nil
	}
	if !ownedByCurrentUser(info) {
		return stateInsecure(path + " is not owned by the current user")
	}
	if info.Mode().Perm() != 0o700 {
		return stateInsecure(fmt.Sprintf("%s has mode %o; it must be 700", path, info.Mode().Perm()))
	}
	return nil
}

func checkPrivateFile(path string, info os.FileInfo) error {
	if info.Mode()&os.ModeSymlink != 0 || !info.Mode().IsRegular() {
		return fmt.Errorf("%s must be a regular file, not a link", path)
	}
	if runtime.GOOS == "windows" {
		return nil
	}
	if !ownedByCurrentUser(info) {
		return fmt.Errorf("%s is not owned by the current user", path)
	}
	if info.Mode().Perm()&0o077 != 0 {
		return fmt.Errorf("%s is accessible to other users; run chmod 600 on it", path)
	}
	return nil
}

func ensureStateDir(root string) error {
	dir := StateDir(root)
	info, err := os.Lstat(dir)
	if errors.Is(err, os.ErrNotExist) {
		if err := os.MkdirAll(root, 0o755); err != nil {
			return stateInsecure(err.Error())
		}
		if err := os.Mkdir(dir, 0o700); err != nil {
			return stateInsecure(err.Error())
		}
		if info, err = os.Lstat(dir); err != nil {
			return stateInsecure(err.Error())
		}
	} else if err != nil {
		return stateInsecure(err.Error())
	}
	return checkStateDirInfo(dir, info)
}

func openLogForAppend(root string) (*os.File, error) {
	if err := ensureStateDir(root); err != nil {
		return nil, err
	}
	path := LogPath(root)
	flags := os.O_WRONLY | os.O_APPEND | noFollow
	info, err := os.Lstat(path)
	switch {
	case errors.Is(err, os.ErrNotExist):
		flags |= os.O_CREATE | os.O_EXCL
	case err != nil:
		return nil, stateInsecure(err.Error())
	default:
		if problem := checkPrivateFile(path, info); problem != nil {
			return nil, stateInsecure(problem.Error())
		}
	}
	file, err := os.OpenFile(path, flags, 0o600)
	if err != nil {
		return nil, stateInsecure("the engine log cannot be opened safely: " + path)
	}
	opened, err := file.Stat()
	if err != nil || checkPrivateFile(path, opened) != nil {
		file.Close()
		return nil, stateInsecure("the engine log is not a private regular file: " + path)
	}
	return file, nil
}

func readLog(root string) ([]byte, error) {
	if err := ensureStateDir(root); err != nil {
		return nil, err
	}
	path := LogPath(root)
	info, err := os.Lstat(path)
	if errors.Is(err, os.ErrNotExist) {
		return nil, nil
	}
	if err != nil {
		return nil, stateInsecure(err.Error())
	}
	if problem := checkPrivateFile(path, info); problem != nil {
		return nil, stateInsecure(problem.Error())
	}
	file, err := os.OpenFile(path, os.O_RDONLY|noFollow, 0)
	if err != nil {
		return nil, stateInsecure("the engine log cannot be opened safely: " + path)
	}
	defer file.Close()
	opened, err := file.Stat()
	if err != nil || !os.SameFile(info, opened) {
		return nil, stateInsecure("the engine log changed while it was read: " + path)
	}
	return io.ReadAll(file)
}
