package update

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"runtime"
	"strconv"
	"strings"
	"time"
)

// ErrUpdateInProgress means another process on this machine is applying an
// update right now.
var ErrUpdateInProgress = errors.New("update: another process is applying an update")

const (
	attemptFile    = "attempt.json"
	applyLockFile  = "apply.lock"
	msiResultFile  = "msi-result.txt"
	staleLockAfter = 15 * time.Minute
)

func keepInStaging(name string) bool {
	return name == attemptFile || name == applyLockFile || name == msiResultFile
}

func currentReleaseInstall() (Install, error) {
	exe, err := os.Executable()
	if err != nil {
		return Install{}, fmt.Errorf("%w: %w", ErrNoInstall, err)
	}
	if resolved, err := filepath.EvalSymlinks(exe); err == nil {
		exe = resolved
	}
	if info, err := os.Stat(exe); err != nil || !info.Mode().IsRegular() {
		return Install{}, fmt.Errorf("%w: %s is not a regular file", ErrNoInstall, exe)
	}
	return DetectReleaseInstall(exe, runtime.GOOS, os.Getenv("LOCALAPPDATA"), os.Getenv("APPIMAGE")), nil
}

func (u *Updater) releaseInstall() bool { return u.Install.Kind != "" }

// attempt records the release this machine last tried to install and the
// version that was running when it did.
type attempt struct {
	Version string `json:"version"`
	From    string `json:"from"`
	At      string `json:"at"`
	Count   int    `json:"count"`
}

// maxAttempts is how often one release is tried from one version before it
// is left alone: a busy installer or a rolled-back swap may succeed later,
// an installer that keeps failing must not run forever.
const maxAttempts = 3

func (u *Updater) attemptPath() (string, error) {
	dir, err := u.stagingDir()
	if err != nil {
		return "", err
	}
	return filepath.Join(dir, attemptFile), nil
}

func (u *Updater) lastAttempt() (attempt, bool) {
	p, err := u.attemptPath()
	if err != nil {
		return attempt{}, false
	}
	raw, err := os.ReadFile(p)
	if err != nil || len(raw) > 4096 {
		return attempt{}, false
	}
	var a attempt
	if json.Unmarshal(raw, &a) != nil || a.Version == "" {
		return attempt{}, false
	}
	return a, true
}

func (u *Updater) recordAttempt(version string) error {
	p, err := u.attemptPath()
	if err != nil {
		return err
	}
	if err := os.MkdirAll(filepath.Dir(p), 0o700); err != nil {
		return fmt.Errorf("update: create %s: %w", filepath.Dir(p), err)
	}
	next := attempt{Version: version, From: u.Platform.Version, At: time.Now().UTC().Format(time.RFC3339), Count: 1}
	if last, ok := u.lastAttempt(); ok && last.Version == version && last.From == u.Platform.Version {
		next.Count = last.Count + 1
	}
	raw, _ := json.Marshal(next)
	tmp := p + ".tmp"
	if err := os.WriteFile(tmp, raw, 0o600); err != nil {
		return fmt.Errorf("update: record the attempt: %w", err)
	}
	if err := os.Rename(tmp, p); err != nil {
		_ = os.Remove(tmp)
		return fmt.Errorf("update: record the attempt: %w", err)
	}
	return nil
}

// holdLastAttempt keeps a release that was rolled back by hand from being
// installed again.
func (u *Updater) holdLastAttempt() {
	last, ok := u.lastAttempt()
	if !ok {
		return
	}
	last.Count = maxAttempts
	p, err := u.attemptPath()
	if err != nil {
		return
	}
	raw, _ := json.Marshal(last)
	_ = os.WriteFile(p, raw, 0o600)
}

// attemptVerdict says whether version may be tried again from the running
// version. An installer that reported success (or a pending reboot) without
// the runner coming back on the new version is not retried; anything else is
// retried up to maxAttempts times.
func (u *Updater) attemptVerdict(version string) (bool, string) {
	last, ok := u.lastAttempt()
	if !ok || last.Version != version || last.From != u.Platform.Version {
		return false, ""
	}
	switch code := u.msiResult(); code {
	case "3010", "1641":
		return true, fmt.Sprintf("release %s was installed at %s and Windows needs a restart to finish it; restart the computer", version, last.At)
	case "0":
		return true, fmt.Sprintf("the installer for release %s reported success at %s but the runner still runs %s; it is not tried again (a newer release will be)",
			version, last.At, u.Platform.Version)
	}
	if last.Count >= maxAttempts {
		detail := ""
		if code := u.msiResult(); code != "" {
			detail = " (last msiexec exit code " + code + ")"
		}
		return true, fmt.Sprintf("release %s failed to install %d times, last at %s%s; it is not tried again (a newer release will be)",
			version, last.Count, last.At, detail)
	}
	return false, ""
}

func (u *Updater) msiResult() string {
	dir, err := u.stagingDir()
	if err != nil {
		return ""
	}
	raw, err := os.ReadFile(filepath.Join(dir, msiResultFile))
	if err != nil || len(raw) > 64 {
		return ""
	}
	return strings.TrimSpace(string(raw))
}

// guardAttempt turns an update into ActionSkipAttempted when attemptVerdict
// says the release must not be tried again.
func (u *Updater) guardAttempt(d Decision) Decision {
	if d.Action != ActionUpdate {
		return d
	}
	if blocked, reason := u.attemptVerdict(d.Version); blocked {
		d.Action = ActionSkipAttempted
		d.Reason = reason
	}
	return d
}

func (u *Updater) lock() (func(), error) {
	dir, err := u.stagingDir()
	if err != nil {
		return nil, err
	}
	if err := os.MkdirAll(dir, 0o700); err != nil {
		return nil, fmt.Errorf("update: create %s: %w", dir, err)
	}
	p := filepath.Join(dir, applyLockFile)
	for range 2 {
		f, err := os.OpenFile(p, os.O_CREATE|os.O_EXCL|os.O_WRONLY, 0o600)
		if err == nil {
			_, _ = f.WriteString(strconv.Itoa(os.Getpid()))
			_ = f.Close()
			return func() { _ = os.Remove(p) }, nil
		}
		if !errors.Is(err, os.ErrExist) {
			return nil, fmt.Errorf("update: take the update lock: %w", err)
		}
		info, statErr := os.Stat(p)
		if statErr != nil || time.Since(info.ModTime()) < staleLockAfter {
			return nil, ErrUpdateInProgress
		}
		_ = os.Remove(p)
	}
	return nil, ErrUpdateInProgress
}

// runRelease is RunOnce for a release-updating installation: a kind that does
// not replace itself is told about the release without downloading it, and
// one that does is applied under the machine-wide lock.
func (u *Updater) runRelease(ctx context.Context, d Decision, out Outcome) (Outcome, error) {
	if !u.Install.Kind.SelfUpdating() {
		out.NotifyOnly = true
		out.Notify = u.Install.Kind.notice(d.Version)
		u.logf("update: %s", out.Notify)
		return out, nil
	}
	unlock, err := u.lock()
	if err != nil {
		return out, err
	}
	defer unlock()
	d = u.guardAttempt(d)
	if d.Action != ActionUpdate {
		out.Action, out.Reason = d.Action, d.Reason
		u.logf("update: %s", d.Reason)
		return out, nil
	}
	staged, err := u.Stage(ctx, d)
	if err != nil {
		return out, err
	}
	applied, err := u.Apply(ctx, staged, d)
	if err != nil {
		return applied, err
	}
	applied.Action, applied.Version = d.Action, d.Version
	if applied.Reason == "" {
		applied.Reason = d.Reason
	}
	return applied, nil
}

func (u *Updater) applyRelease(ctx context.Context, staged string, d Decision, out Outcome) (Outcome, error) {
	kind := u.Install.Kind
	if !kind.SelfUpdating() {
		out.NotifyOnly = true
		out.Notify = kind.notice(d.Version)
		return out, nil
	}
	if d.Artifact.Format != kind.Format() {
		return out, fmt.Errorf("%w: a %s artifact for a %s installation", ErrFormatMismatch, d.Artifact.Format, kind)
	}
	if kind == KindMSI {
		if err := u.checkSiblings(); err != nil {
			u.logf("update: %v", err)
			return out, err
		}
	}
	if err := u.recordAttempt(d.Version); err != nil {
		return out, err
	}
	if kind == KindMSI {
		return u.applyMSIRelease(ctx, staged, d, out)
	}
	if err := applyBundle(u.Install.Root, staged, kind); err != nil {
		return out, err
	}
	u.recordApplied(d.Version)
	out.Applied = true
	out.RestartRequired = true
	out.Relaunch = u.relaunchCommand()
	out.Backup = filepath.Join(u.Install.Root, bundlePrevDir)
	out.Reason = fmt.Sprintf("release %s installed into %s; it takes effect the next time the runner starts", d.Version, u.Install.Root)
	u.logf("update: %s", out.Reason)
	return out, nil
}

func (u *Updater) rollbackRelease() error {
	switch u.Install.Kind {
	case KindDaemonBundle, KindDesktopBundle:
		if err := rollbackBundle(u.Install.Root); err != nil {
			return err
		}
		u.holdLastAttempt()
		u.logf("update: rolled back %s to the previous release", u.Install.Root)
		return nil
	case KindMSI:
		return fmt.Errorf("update: an MSI installation is rolled back by running the previous release's installer from %s", GitHubReleasesPage)
	default:
		return fmt.Errorf("update: this installation (%s) does not update itself, so there is nothing to roll back", u.Install.Kind)
	}
}

// relaunchCommand is Relaunch with its program taken from the installation
// folder: after a bundle swap the running image resolves to the folder the
// previous release was moved to, and that copy must never be started.
func (u *Updater) relaunchCommand() []string {
	if len(u.Relaunch) == 0 {
		return nil
	}
	argv := append([]string(nil), u.Relaunch...)
	if u.Install.Root != "" {
		argv[0] = filepath.Join(u.Install.Root, filepath.Base(argv[0]))
	}
	return argv
}

// AttemptStatus is the one line `status` prints about the last install
// attempt, or "" when there is none, it succeeded, or it will be retried.
func (u *Updater) AttemptStatus() string {
	last, ok := u.lastAttempt()
	if !ok {
		return ""
	}
	_, reason := u.attemptVerdict(last.Version)
	return reason
}
