package capture

import (
	"regexp"
	"slices"
	"strconv"
	"strings"
)

// CapabilityEditorPlayback is shown only by the editor's own timecode advancing during playback.
const CapabilityEditorPlayback = "editorPlayback"

var timecodePattern = regexp.MustCompile(`^(\d{2,}):(\d{2}):(\d{2}):(\d{2,3})$`)

// JudgeEditorPlayback turns the page's timecode samples into a status and, unless passed, a reason.
func JudgeEditorPlayback(editor any, caps map[string]bool) (Status, string) {
	sample, ok := editor.(map[string]any)
	if !ok {
		return StatusNotRun, "the editor playback step did not run"
	}
	if failure, failed := sample["error"].(string); failed {
		return StatusNotRun, "the editor playback step failed: " + failure
	}
	const notFound = "the editor time display was not found"
	found, _ := sample["timeDisplayFound"].(bool)
	before, readable := parseTimecode(sample["timecodeBefore"])
	if !found || !readable {
		return StatusAbsent, notFound
	}
	during, _ := sample["timecodeDuring"].([]any)
	readable = false
	for _, value := range during {
		at, ok := parseTimecode(value)
		if !ok {
			continue
		}
		readable = true
		if slices.Compare(at, before) > 0 {
			return StatusPassed, ""
		}
	}
	if !readable {
		return StatusAbsent, notFound + " during playback"
	}
	reason := "the timecode did not advance from " + strings.TrimSpace(sample["timecodeBefore"].(string))
	if ready, reported := sample["previewReady"].(bool); reported && !ready {
		reason += "; the preview was not ready when playback was started"
	}
	if noGPU(caps) || noAudio(caps) {
		return StatusNeedsManual, reason
	}
	return StatusAbsent, reason
}

func parseTimecode(value any) ([]int, bool) {
	text, _ := value.(string)
	match := timecodePattern.FindStringSubmatch(strings.TrimSpace(text))
	if match == nil {
		return nil, false
	}
	parts := make([]int, 0, len(match)-1)
	for _, field := range match[1:] {
		n, err := strconv.Atoi(field)
		if err != nil {
			return nil, false
		}
		parts = append(parts, n)
	}
	return parts, true
}
