package ui

import (
	"context"
	"testing"
	"time"

	"github.com/ReelBolt/reelbolt/runner/internal/config"
	"github.com/ReelBolt/reelbolt/runner/internal/update"
)

type fakeDesktopUpdater struct {
	out   update.Outcome
	err   error
	runs  int
	gate  update.Gate
	built []string
}

func (f *fakeDesktopUpdater) RunOnce(context.Context) (update.Outcome, error) {
	f.runs++
	return f.out, f.err
}

func (f *fakeDesktopUpdater) SetGate(g update.Gate) { f.gate = g }

type desktopProbe struct {
	fake      *fakeDesktopUpdater
	idle      bool
	restarted int
	quit      int
}

func (p *desktopProbe) options() DesktopUpdateOptions {
	return DesktopUpdateOptions{
		New: func(cfg *config.Config) (DesktopUpdater, error) {
			p.fake.built = append(p.fake.built, cfg.UpdateChannelOr())
			return p.fake, nil
		},
		Idle:    func() bool { return p.idle },
		Restart: func(update.Outcome) error { p.restarted++; return nil },
		Quit:    func() { p.quit++ },
	}
}

func TestDesktopUpdateAppliesThenRestarts(t *testing.T) {
	// Given an idle desktop app and an update that applies
	s, cleanup := newTestShell(t, nil)
	defer cleanup()
	p := &desktopProbe{fake: &fakeDesktopUpdater{out: update.Outcome{Applied: true, Version: "2.0.0"}}, idle: true}
	// When one check runs
	_, done := s.desktopUpdateOnce(context.Background(), p.options())
	// Then the app restarts on the new version and quits
	if !done || p.fake.runs != 1 || p.restarted != 1 || p.quit != 1 {
		t.Fatalf("done=%v runs=%d restarted=%d quit=%d", done, p.fake.runs, p.restarted, p.quit)
	}
	if p.fake.gate == nil || p.fake.gate.Busy() {
		t.Fatal("the job gate was not installed")
	}
}

func TestDesktopUpdateLetsTheInstallerRelaunch(t *testing.T) {
	s, cleanup := newTestShell(t, nil)
	defer cleanup()
	p := &desktopProbe{fake: &fakeDesktopUpdater{out: update.Outcome{Applied: true, RelaunchHandled: true}}, idle: true}
	s.desktopUpdateOnce(context.Background(), p.options())
	if p.restarted != 0 || p.quit != 1 {
		t.Fatalf("restarted=%d quit=%d", p.restarted, p.quit)
	}
}

func TestDesktopUpdateWaitsForTheEditor(t *testing.T) {
	// Given the editor is open
	s, cleanup := newTestShell(t, nil)
	defer cleanup()
	p := &desktopProbe{fake: &fakeDesktopUpdater{out: update.Outcome{Applied: true}}, idle: false}
	// When a check is due
	_, done := s.desktopUpdateOnce(context.Background(), p.options())
	// Then nothing is checked or applied
	if done || p.fake.runs != 0 || p.quit != 0 {
		t.Fatalf("done=%v runs=%d quit=%d", done, p.fake.runs, p.quit)
	}
}

func TestDesktopUpdateHeldBackByAJobRetriesSoon(t *testing.T) {
	// Given a job starts after the check and holds the install back
	s, cleanup := newTestShell(t, nil)
	defer cleanup()
	p := &desktopProbe{fake: &fakeDesktopUpdater{err: update.ErrJobRunning}, idle: true}
	o := p.options()
	o.Interval = 6 * time.Hour
	o.BusyRetry = 7 * time.Minute
	// When one check runs
	next, done := s.desktopUpdateOnce(context.Background(), o)
	// Then the next check comes after the short retry, not the full interval
	if done || next != 7*time.Minute {
		t.Fatalf("done=%v next=%v", done, next)
	}
}

func TestDesktopUpdateHonoursAutoUpdateOff(t *testing.T) {
	off := false
	s, cleanup := newTestShell(t, func(o *Options) { o.Config.AutoUpdate = &off })
	defer cleanup()
	p := &desktopProbe{fake: &fakeDesktopUpdater{out: update.Outcome{Applied: true}}, idle: true}
	s.desktopUpdateOnce(context.Background(), p.options())
	if p.fake.runs != 0 {
		t.Fatalf("checked %d times with autoUpdate off", p.fake.runs)
	}
}

func TestDesktopUpdateUsesTheConfiguredChannel(t *testing.T) {
	s, cleanup := newTestShell(t, func(o *Options) { o.Config.UpdateChannel = "beta" })
	defer cleanup()
	p := &desktopProbe{fake: &fakeDesktopUpdater{}, idle: true}
	s.desktopUpdateOnce(context.Background(), p.options())
	if len(p.fake.built) != 1 || p.fake.built[0] != "beta" {
		t.Fatalf("built for %v", p.fake.built)
	}
}
