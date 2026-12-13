package update

import (
	"fmt"
	"os"
	"path/filepath"
	"strconv"
	"strings"

	"github.com/ReelBolt/reelbolt/runner/internal/config"
)

// ErrSiblingBusy means another runner process from the installation folder is
// running a job, or cannot say whether it is, so the installer must not stop it.
var ErrSiblingBusy = fmt.Errorf("%w: another runner process from this installation is busy or its state is unknown", ErrJobRunning)

const (
	activityIdle = "idle"
	activityBusy = "busy"
)

// ActivityDir is where each runner process of a release-updating build says
// whether it is running a job: one file per process id.
func ActivityDir() (string, error) {
	cache, err := config.CacheDir()
	if err != nil {
		return "", err
	}
	return filepath.Join(cache, "update", "activity"), nil
}

// PublishActivity records whether this process is running a job. It does
// nothing in a build that does not update from GitHub releases.
func PublishActivity(busy bool) error {
	if !ReleasesEnabled() {
		return nil
	}
	dir, err := ActivityDir()
	if err != nil {
		return err
	}
	return writeActivity(dir, os.Getpid(), busy)
}

// ClearActivity removes this process's record, for a process that is about
// to exit, so a later process that reuses the id is not taken for idle.
func ClearActivity() {
	if !ReleasesEnabled() {
		return
	}
	if dir, err := ActivityDir(); err == nil {
		_ = os.Remove(filepath.Join(dir, strconv.Itoa(os.Getpid())))
	}
}

func writeActivity(dir string, pid int, busy bool) error {
	if err := os.MkdirAll(dir, 0o700); err != nil {
		return err
	}
	state := activityIdle
	if busy {
		state = activityBusy
	}
	p := filepath.Join(dir, strconv.Itoa(pid))
	tmp := p + ".tmp"
	if err := os.WriteFile(tmp, []byte(state), 0o600); err != nil {
		return err
	}
	return os.Rename(tmp, p)
}

// busySiblings returns the processes, other than self, that are running a job
// or have published nothing: only a process that said "idle" may be stopped.
func busySiblings(dir string, pids []int, self int) []int {
	var busy []int
	for _, pid := range pids {
		if pid == self {
			continue
		}
		raw, err := os.ReadFile(filepath.Join(dir, strconv.Itoa(pid)))
		if err != nil || strings.TrimSpace(string(raw)) != activityIdle {
			busy = append(busy, pid)
		}
	}
	return busy
}

func errSiblingsBusy(pids []int) error {
	if len(pids) == 0 {
		return nil
	}
	ids := make([]string, len(pids))
	for i, p := range pids {
		ids[i] = strconv.Itoa(p)
	}
	return fmt.Errorf("%w (process %s); the update is deferred", ErrSiblingBusy, strings.Join(ids, ", "))
}
