package capture

import "time"

const (
	PhasePageRan      = "page-ran"
	PhaseSelftestDone = "selftest-done"
	PhaseScriptRan    = "boot"
)

type Session struct {
	Results     <-chan map[string]any
	Phases      <-chan string
	Total       time.Duration
	SelftestFor time.Duration
	ScriptFor   time.Duration
	Tick        <-chan time.Time
	OpenEditor  func()
	OnPhase     func(phase string)
}

type Outcome struct {
	Result map[string]any
	Code   int
	Seen   []string
}

func (s Session) Collect() Outcome {
	total := time.After(s.Total)
	selftest := time.After(s.SelftestFor)
	var script <-chan time.Time
	var seen []string
	pageRan, opened := false, false
	open := func() {
		if opened {
			return
		}
		opened = true
		selftest = nil
		script = time.After(s.ScriptFor)
		s.OpenEditor()
	}
	failed := func(code int, reason string) Outcome {
		return Outcome{Result: map[string]any{"error": reason}, Code: code, Seen: seen}
	}
	for {
		select {
		case result := <-s.Results:
			return Outcome{Result: result, Code: ExitPass, Seen: seen}
		case phase := <-s.Phases:
			seen = append(seen, phase)
			s.OnPhase(phase)
			switch phase {
			case PhasePageRan:
				pageRan = true
			case PhaseSelftestDone:
				open()
			case PhaseScriptRan:
				script = nil
			}
		case <-s.Tick:
			s.OnPhase("tick")
		case <-selftest:
			if !pageRan {
				return failed(ExitScriptNeverRan, "PROBE_PAGE_NEVER_RAN: the probe's own self-test page never ran its script")
			}
			open()
		case <-script:
			return failed(ExitScriptNeverRan, "PROBE_SCRIPT_NEVER_RAN: the injected probe script never ran on the editor page")
		case <-total:
			return failed(ExitTimeout, "timed out before the page reported a result")
		}
	}
}
