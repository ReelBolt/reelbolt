package capture

import (
	"strings"
	"testing"
)

func editorSample(found bool, before string, during ...any) map[string]any {
	return map[string]any{"timeDisplayFound": found, "timecodeBefore": before, "timecodeDuring": during, "previewReady": true}
}

func TestEditorPlaybackVerdict(t *testing.T) {
	software := map[string]bool{CapabilitySoftwareRenderer: true}
	silent := map[string]bool{CapabilityAudioOutput: false}
	moving := editorSample(true, "00:00:00:00", "00:00:01:12", "00:00:03:29")
	still := editorSample(true, "00:00:00:00", "00:00:00:00")
	for _, c := range []struct {
		name   string
		editor any
		caps   map[string]bool
		want   Status
		reason string
	}{
		{"advances", moving, nil, StatusPassed, ""},
		{"advances on software", moving, software, StatusPassed, ""},
		{"wraps after advancing", editorSample(true, "00:00:00:00", "00:00:02:00", "00:00:00:00"), nil, StatusPassed, ""},
		{"still", still, nil, StatusAbsent, "did not advance"},
		{"backwards", editorSample(true, "00:00:05:00", "00:00:01:00"), nil, StatusAbsent, "did not advance"},
		{"still on software", still, software, StatusNeedsManual, "did not advance"},
		{"still without audio", still, silent, StatusNeedsManual, "did not advance"},
		{"not found", editorSample(false, ""), nil, StatusAbsent, "not found"},
		{"not found on software", editorSample(false, ""), software, StatusAbsent, "not found"},
		{"unreadable samples", editorSample(true, "soon", "later"), software, StatusAbsent, "not found"},
		{"script error", map[string]any{"error": "timed out"}, nil, StatusNotRun, "timed out"},
		{"never ran", nil, software, StatusNotRun, "did not run"},
	} {
		status, reason := JudgeEditorPlayback(c.editor, c.caps)
		if status != c.want || !strings.Contains(reason, c.reason) || (c.reason == "") != (reason == "") {
			t.Errorf("%s: %s %q", c.name, status, reason)
		}
	}
}

func TestEditorPlaybackReasonSaysThePreviewWasNotReady(t *testing.T) {
	sample := editorSample(true, "00:00:00:00", "00:00:00:00")
	sample["previewReady"] = false
	if _, reason := JudgeEditorPlayback(sample, nil); !strings.Contains(reason, "preview was not ready") {
		t.Fatal(reason)
	}
}
