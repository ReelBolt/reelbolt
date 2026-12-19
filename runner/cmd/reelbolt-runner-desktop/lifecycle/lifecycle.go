// Package lifecycle holds the desktop shell's small pure policies: the window's
// fate on close, when the editor and engine count as idle for an update, which
// hosts can be asked to choose a project, and the shape of a manual update
// check's answer. They are pure, with no Wails or cgo dependency, so they are
// tested on any machine rather than only inside the Wails build that needs a
// GUI toolchain. The Wails host calls these; it never re-decides them.
package lifecycle

import (
	"time"

	"github.com/ReelBolt/reelbolt/runner/internal/ui"
	"github.com/ReelBolt/reelbolt/runner/internal/update"
)

// WindowClose is the app's stance on closing its last window.
type WindowClose struct {
	LinuxDisableQuit   bool
	WindowsDisableQuit bool
	HideOnClose        bool
}

// WindowClosePolicy reports how the app keeps running when its window closes:
// closing the last window never quits the process on either platform, and the
// close hides the window instead of letting Wails destroy it, so the tray can
// open the window again later in the session.
func WindowClosePolicy() WindowClose {
	return WindowClose{LinuxDisableQuit: true, WindowsDisableQuit: true, HideOnClose: true}
}

// EditorIdle reports that no editor window is open and the engine is not in the
// middle of starting up, so an update may be applied.
func EditorIdle(editorOpen bool, engineStatus ui.EngineStatus) bool {
	if editorOpen {
		return false
	}
	if engineStatus == ui.EngineStarting {
		return false
	}
	return true
}

// CanAskProject reports whether the host can be asked to choose a project.
func CanAskProject(goos string) bool {
	return goos == "linux"
}

// UpdateViewFromDecision is what a manual "check for updates" reports.
func UpdateViewFromDecision(d update.Decision, currentVersion, channel string, checkedAt time.Time) ui.UpdateView {
	return ui.UpdateView{
		CheckedAt:      checkedAt.UTC().Format(time.RFC3339),
		CurrentVersion: currentVersion,
		Channel:        channel,
		Action:         string(d.Action),
		ReleaseVersion: d.Version,
		Reason:         d.Reason,
		StopTakingJobs: d.StopTakingJobs,
	}
}
