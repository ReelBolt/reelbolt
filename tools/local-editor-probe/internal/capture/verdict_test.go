package capture

import (
	"net/http"
	"net/http/httptest"
	"strings"
	"testing"
	"time"
)

var required = []string{"webgl2", "videoDecoderH264", "audioDecoderAAC", "mediaSource", "videoPlayback", "frameUpload"}

func all(value bool) map[string]bool {
	caps := map[string]bool{}
	for _, name := range required {
		caps[name] = value
	}
	return caps
}

func TestHardwareBoundCapabilitiesAreNeverPassedWithoutHardware(t *testing.T) {
	// Given a software renderer When every check succeeds Then GPU capabilities still need a manual run
	caps := all(true)
	caps[CapabilitySoftwareRenderer] = true
	statuses := Classify(required, caps)
	if statuses["webgl2"] != StatusNeedsManual || statuses["frameUpload"] != StatusNeedsManual || statuses["videoPlayback"] != StatusPassed {
		t.Fatalf("%v", statuses)
	}
	if code := CapabilityExit(statuses); code != ExitNeedsManual {
		t.Fatalf("exit %d", code)
	}
}

func TestAbsentIsDistinctFromNeedsManualAndNotRun(t *testing.T) {
	caps := all(true)
	caps["audioDecoderAAC"] = false
	if got := Classify(required, caps)["audioDecoderAAC"]; got != StatusAbsent {
		t.Fatalf("with no audio information: %s", got)
	}
	caps[CapabilityAudioOutput] = false
	if got := Classify(required, caps)["audioDecoderAAC"]; got != StatusNeedsManual {
		t.Fatalf("with no audio device: %s", got)
	}
	delete(caps, "videoPlayback")
	statuses := Classify(required, caps)
	if statuses["videoPlayback"] != StatusNotRun || CapabilityExit(statuses) != ExitMissingCapability {
		t.Fatalf("%v", statuses)
	}
	if CapabilityExit(Classify(required, all(true))) != ExitPass {
		t.Fatal("a machine with everything does not pass")
	}
}

func session(phases chan string, opened *bool) Session {
	return Session{
		Results:     make(chan map[string]any),
		Phases:      phases,
		Total:       2 * time.Second,
		SelftestFor: 30 * time.Millisecond,
		ScriptFor:   30 * time.Millisecond,
		OpenEditor:  func() { *opened = true },
		OnPhase:     func(string) {},
	}
}

func TestSessionNamesAPageThatNeverRan(t *testing.T) {
	opened := false
	got := session(make(chan string), &opened).Collect()
	if got.Code != ExitScriptNeverRan || opened || !strings.HasPrefix(got.Result["error"].(string), "PROBE_PAGE_NEVER_RAN") {
		t.Fatalf("%+v opened=%v", got, opened)
	}
}

func TestSessionNamesAnInjectedScriptThatNeverRan(t *testing.T) {
	phases := make(chan string, 2)
	phases <- PhasePageRan
	phases <- PhaseSelftestDone
	opened := false
	got := session(phases, &opened).Collect()
	if got.Code != ExitScriptNeverRan || !opened || !strings.HasPrefix(got.Result["error"].(string), "PROBE_SCRIPT_NEVER_RAN") {
		t.Fatalf("%+v opened=%v", got, opened)
	}
}

func TestReceiverServesTheSelftestAndRecordsItsPosts(t *testing.T) {
	report := NewReport()
	handler := NewReceiverHandler("tok", make(chan map[string]any, 1), make(chan string, 1), report)
	serve := func(method, target, body string) int {
		w := httptest.NewRecorder()
		handler.ServeHTTP(w, httptest.NewRequestWithContext(t.Context(), method, target, strings.NewReader(body)))
		return w.Code
	}
	if serve(http.MethodGet, "/selftest?t=tok", "") != http.StatusOK || serve(http.MethodGet, "/selftest?t=no", "") != http.StatusForbidden {
		t.Fatal("selftest page access")
	}
	serve(http.MethodPost, "/capability?t=tok", `{"name":"webgl2","value":true,"detail":"x"}`)
	serve(http.MethodPost, "/error?t=tok", `{"message":"boom"}`)
	caps, _, errs := report.Snapshot()
	if !caps["webgl2"] || len(errs) != 1 || errs[0] != "boom" {
		t.Fatalf("%v %v", caps, errs)
	}
}
