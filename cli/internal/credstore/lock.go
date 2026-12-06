package credstore

import (
	"context"
	"fmt"
	"os"
	"path/filepath"
	"time"

	"github.com/ReelBolt/reelbolt/cli/internal/exitcode"
)

const lockPollInterval = 25 * time.Millisecond

func (s *Store) Lock(ctx context.Context, timeout time.Duration) (func(), error) {
	if err := os.MkdirAll(s.dir, 0o700); err != nil {
		return nil, exitcode.Wrap(exitcode.Unexpected, "credential_lock", err)
	}
	if err := s.checkDir(); err != nil {
		return nil, err
	}
	path := filepath.Join(s.dir, "credentials.lock")
	if info, err := os.Lstat(path); err == nil && info.Mode()&os.ModeSymlink != 0 {
		return nil, unsafe(fmt.Sprintf("%s is a symbolic link", path))
	}
	file, err := os.OpenFile(path, os.O_CREATE|os.O_RDWR, 0o600)
	if err != nil {
		return nil, exitcode.Wrap(exitcode.Unexpected, "credential_lock", err)
	}
	deadline := time.Now().Add(timeout)
	for {
		locked, err := tryLock(file)
		if err != nil {
			_ = file.Close()
			return nil, exitcode.Wrap(exitcode.Unexpected, "credential_lock", err)
		}
		if locked {
			return func() {
				unlock(file)
				_ = file.Close()
			}, nil
		}
		if time.Now().After(deadline) || ctx.Err() != nil {
			_ = file.Close()
			return nil, exitcode.New(exitcode.Unexpected, "credential_lock_timeout", "another reelbolt process is updating the stored credential; try again")
		}
		time.Sleep(lockPollInterval)
	}
}
