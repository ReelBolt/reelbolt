package lifecycle

import (
	"testing"
	"time"

	"github.com/ReelBolt/reelbolt/runner/internal/ui"
	"github.com/ReelBolt/reelbolt/runner/internal/update"
)

func TestWindowCloseKeepsTheAppAlive(t *testing.T) {
	p := WindowClosePolicy()
	if !p.LinuxDisableQuit {
		t.Error("linux: closing the last window must keep the tray, runner and engine alive")
	}
	if !p.WindowsDisableQuit {
		t.Error("windows: closing the last window must keep the tray, runner and engine alive")
	}
	if !p.HideOnClose {
		t.Error("the close must hide the window instead of letting Wails destroy it: a destroyed window is never reopened by the tray")
	}
}

func TestEditorIdle(t *testing.T) {
	cases := []struct {
		name       string
		editorOpen bool
		status     ui.EngineStatus
		wantIdle   bool
	}{
		{"an open editor window is never idle", true, ui.EngineReady, false},
		{"a starting engine is busy", false, ui.EngineStarting, false},
		{"a ready engine with no window open is idle", false, ui.EngineReady, true},
		{"a stopped engine is idle", false, ui.EngineStopped, true},
		{"a failed engine is idle", false, ui.FailedStatus("engine_exited"), true},
	}
	for _, c := range cases {
		t.Run(c.name, func(t *testing.T) {
			if got := EditorIdle(c.editorOpen, c.status); got != c.wantIdle {
				t.Fatalf("EditorIdle(%v, %q) = %v, want %v", c.editorOpen, c.status, got, c.wantIdle)
			}
		})
	}
}

func TestCanAskProject(t *testing.T) {
	if !CanAskProject("linux") {
		t.Error("linux can be asked to choose a project")
	}
	if CanAskProject("windows") {
		t.Error("windows cannot show a list, so it must refuse rather than pick a project")
	}
	if CanAskProject("darwin") {
		t.Error("an unsupported host cannot be asked")
	}
}

func TestUpdateViewFromDecision(t *testing.T) {
	d := update.Decision{
		Action:         update.ActionUpdate,
		Version:        "1.2.3",
		Reason:         "a newer version is available",
		StopTakingJobs: true,
	}
	v := UpdateViewFromDecision(d, "1.2.2", "stable", time.Date(2026, 12, 18, 0, 0, 0, 0, time.UTC))
	if v.CurrentVersion != "1.2.2" {
		t.Errorf("CurrentVersion = %q, want 1.2.2", v.CurrentVersion)
	}
	if v.Channel != "stable" {
		t.Errorf("Channel = %q, want stable", v.Channel)
	}
	if v.Action != string(update.ActionUpdate) {
		t.Errorf("Action = %q, want update", v.Action)
	}
	if v.ReleaseVersion != "1.2.3" {
		t.Errorf("ReleaseVersion = %q, want 1.2.3", v.ReleaseVersion)
	}
	if v.Reason != "a newer version is available" {
		t.Errorf("Reason = %q", v.Reason)
	}
	if !v.StopTakingJobs {
		t.Error("StopTakingJobs was not carried through")
	}
	if v.CheckedAt == "" {
		t.Error("CheckedAt was not set")
	}
}
