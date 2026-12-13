package capture

type Status string

const (
	StatusPassed      Status = "passed"
	StatusAbsent      Status = "absent"
	StatusNeedsManual Status = "needs-manual-hardware"
	StatusNotRun      Status = "not-run"
)

const (
	ExitPass              = 0
	ExitMissingCapability = 1
	ExitTimeout           = 2
	ExitSetup             = 3
	ExitScriptNeverRan    = 4
	ExitNeedsManual       = 5
)

var verdictNames = map[int]string{
	ExitPass:              "PROBE_PASS",
	ExitMissingCapability: "PROBE_CAPABILITY_ABSENT",
	ExitTimeout:           "PROBE_TIMEOUT",
	ExitSetup:             "PROBE_SETUP_FAILED",
	ExitScriptNeverRan:    "PROBE_SCRIPT_NEVER_RAN",
	ExitNeedsManual:       "PROBE_NEEDS_MANUAL_HARDWARE",
}

func VerdictName(code int) string { return verdictNames[code] }

const (
	CapabilitySoftwareRenderer = "softwareRenderer"
	CapabilityAudioOutput      = "audioOutputDevice"
)

func Classify(required []string, caps map[string]bool) map[string]Status {
	noGPU, noAudio := noGPU(caps), noAudio(caps)
	statuses := map[string]Status{}
	for _, name := range required {
		value, reported := caps[name]
		switch {
		case !reported:
			statuses[name] = StatusNotRun
		case noGPU && (name == "webgl2" || name == "frameUpload"):
			statuses[name] = StatusNeedsManual
		case value:
			statuses[name] = StatusPassed
		case noGPU && (name == "videoDecoderH264" || name == "videoPlayback"):
			statuses[name] = StatusNeedsManual
		case noAudio && name == "audioDecoderAAC":
			statuses[name] = StatusNeedsManual
		default:
			statuses[name] = StatusAbsent
		}
	}
	return statuses
}

func noGPU(caps map[string]bool) bool {
	webgl, reported := caps["webgl2"]
	return caps[CapabilitySoftwareRenderer] || (reported && !webgl)
}

func noAudio(caps map[string]bool) bool {
	audio, reported := caps[CapabilityAudioOutput]
	return reported && !audio
}

func CapabilityExit(statuses map[string]Status) int {
	code := ExitPass
	for _, status := range statuses {
		switch status {
		case StatusAbsent, StatusNotRun:
			return ExitMissingCapability
		case StatusNeedsManual:
			code = ExitNeedsManual
		case StatusPassed:
		}
	}
	return code
}
