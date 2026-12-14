package ui

import (
	"strings"
	"testing"
)

func TestEditorViewStatesCarryAReason(t *testing.T) {
	// Given an engine that has not been started
	e := NewEngine(EngineConfig{Root: t.TempDir()})

	// Then the editor can be opened on a supported system
	v := EditorViewFor(e, "linux", false)
	if !v.Enabled || v.Reason != "" {
		t.Fatalf("stopped engine: %+v", v)
	}

	// And an unsupported system is refused with the same message the tray path reports
	v = EditorViewFor(e, "windows", false)
	if v.Enabled || v.Reason != errorMessages[CodeEditorWindowOS] {
		t.Fatalf("unsupported: %+v", v)
	}

	// And a launch already under way is refused with a reason
	v = EditorViewFor(e, "linux", true)
	if v.Enabled || v.Reason == "" {
		t.Fatalf("opening: %+v", v)
	}

	// And a failed attempt stays retryable and says why
	e.Report(CodeNoProject)
	v = EditorViewFor(e, "linux", false)
	if !v.Enabled || v.Reason != errorMessages[CodeNoProject] || !strings.Contains(v.Status, CodeNoProject) {
		t.Fatalf("failed: %+v", v)
	}
}

func TestOpenEditorActionUsesTheHostOpenerOrSaysWhy(t *testing.T) {
	// Given an app whose host can open the editor
	opened := 0
	opening := false
	engine := NewEngine(EngineConfig{Root: t.TempDir(), WindowsEditorHost: true})
	s, done := newTestShell(t, nil)
	defer done()
	app := NewApp(s, AppOptions{Editor: &EditorControl{
		Engine:  engine,
		Open:    func() { opened++ },
		Opening: func() bool { return opening },
	}})

	// When the action runs
	res, err := app.Do(ActionOpenEditor, "")

	// Then the host opener ran and the view describes the editor
	if err != nil || !res.OK || opened != 1 || res.Message == "" || res.View.Editor == nil {
		t.Fatalf("open: res=%+v err=%v opened=%d", res, err, opened)
	}

	// When a launch is already under way
	opening = true
	res, err = app.Do(ActionOpenEditor, "")

	// Then nothing is started twice and the reason is returned
	if err == nil || res.OK || res.Message == "" || opened != 1 {
		t.Fatalf("busy: res=%+v err=%v opened=%d", res, err, opened)
	}
}

func TestOpenEditorActionWithoutAHostIsRefused(t *testing.T) {
	// Given an app with no editor host
	s, done := newTestShell(t, nil)
	defer done()

	// Then the action refuses with a sentence
	res, err := NewApp(s, AppOptions{}).Do(ActionOpenEditor, "")
	if err == nil || res.Message == "" || res.View.Editor != nil {
		t.Fatalf("res=%+v err=%v", res, err)
	}
}
