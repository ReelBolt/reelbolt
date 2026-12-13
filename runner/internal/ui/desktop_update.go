package ui

import (
	"context"
	"errors"
	"time"

	"github.com/ReelBolt/reelbolt/runner/internal/config"
	"github.com/ReelBolt/reelbolt/runner/internal/update"
)

// DesktopUpdater is one release attempt as the desktop app runs it.
// *update.Updater implements it.
type DesktopUpdater interface {
	RunOnce(ctx context.Context) (update.Outcome, error)
	SetGate(gate update.Gate)
}

// DesktopUpdateOptions wires the desktop app's background release check.
type DesktopUpdateOptions struct {
	// New builds an updater for the current configuration, so a channel
	// change takes effect at the next check.
	New func(cfg *config.Config) (DesktopUpdater, error)
	// Idle reports that no editor window is open and the local engine is not
	// working. Nil means always idle.
	Idle func() bool
	// Restart brings the app back on the new version once it has quit.
	Restart func(out update.Outcome) error
	// Quit ends the app cleanly.
	Quit func()
	// FirstDelay and Interval default to 90 seconds and the configured
	// update interval.
	FirstDelay time.Duration
	Interval   time.Duration
	// Busy retries sooner when the app was busy. Default 10 minutes.
	BusyRetry time.Duration
}

// RunDesktopUpdates checks for a release in the background until ctx ends,
// honouring the autoUpdate setting and the channel, and applies one only when
// no job runs and no editor work is open. After an apply it restarts the app.
func (s *Shell) RunDesktopUpdates(ctx context.Context, o DesktopUpdateOptions) {
	if o.New == nil {
		return
	}
	delay := o.FirstDelay
	if delay <= 0 {
		delay = 90 * time.Second
	}
	timer := time.NewTimer(delay)
	defer timer.Stop()
	for {
		select {
		case <-ctx.Done():
			return
		case <-timer.C:
		}
		next, done := s.desktopUpdateOnce(ctx, o)
		if done {
			return
		}
		timer.Reset(next)
	}
}

func (s *Shell) desktopBusy(o DesktopUpdateOptions) bool {
	if d := s.currentDaemon(); d != nil && d.Busy() {
		return true
	}
	return o.Idle != nil && !o.Idle()
}

func (s *Shell) desktopUpdateOnce(ctx context.Context, o DesktopUpdateOptions) (time.Duration, bool) {
	cfg := s.config()
	interval := o.Interval
	if interval <= 0 {
		interval = cfg.UpdateInterval()
	}
	if interval <= 0 {
		interval = 6 * time.Hour
	}
	busyRetry := o.BusyRetry
	if busyRetry <= 0 {
		busyRetry = 10 * time.Minute
	}
	if !cfg.UpdatesEnabled() {
		return interval, false
	}
	if s.desktopBusy(o) {
		s.log.Printf("update: a job or the editor is in use; deferring the update check")
		return busyRetry, false
	}
	up, err := o.New(cfg)
	if err != nil {
		s.log.Printf("auto-update is off: %v", err)
		return interval, false
	}
	up.SetGate(update.GateFunc(func() bool { return s.desktopBusy(o) }))
	out, err := up.RunOnce(ctx)
	if err != nil {
		s.log.Printf("update: %v", err)
		if errors.Is(err, update.ErrJobRunning) {
			return busyRetry, false
		}
		return interval, false
	}
	if out.NotifyOnly && out.Notify != "" {
		s.log.Printf("%s", out.Notify)
	}
	if !out.Applied {
		if out.Reason != "" {
			s.log.Printf("update: %s", out.Reason)
		}
		return interval, false
	}
	s.setUpdate(UpdateView{
		CheckedAt:      time.Now().UTC().Format(time.RFC3339),
		CurrentVersion: s.opts.Version,
		Channel:        cfg.UpdateChannelOr(),
		Action:         string(out.Action),
		ReleaseVersion: out.Version,
		Reason:         out.Reason,
		RestartNeeded:  true,
	})
	s.log.Printf("update: %s; restarting", out.Reason)
	if !out.RelaunchHandled && o.Restart != nil {
		if err := o.Restart(out); err != nil {
			s.log.Printf("update: the new version is installed but the app could not restart itself: %v", err)
			return interval, true
		}
	}
	if o.Quit != nil {
		o.Quit()
	}
	return interval, true
}
