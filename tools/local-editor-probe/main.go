package main

import (
	"context"
	_ "embed"
	"encoding/json"
	"errors"
	"flag"
	"fmt"
	"net"
	"net/http"
	"net/url"
	"os"
	"path/filepath"
	"runtime"
	"slices"
	"strings"
	"sync"
	"time"

	"github.com/ReelBolt/reelbolt/tools/local-editor-probe/internal/capture"
	"github.com/wailsapp/wails/v3/pkg/application"
	"github.com/wailsapp/wails/v3/pkg/events"
)

//go:embed probe.js
var probeScript string

const (
	defaultRequired = "webgl2,videoDecoderH264,audioDecoderAAC,mediaSource,videoPlayback,frameUpload,editorPlayback"
	selftestLimit   = 30 * time.Second
	scriptLimit     = 60 * time.Second
)

type options struct {
	target     string
	outDir     string
	mediaURL   string
	required   []string
	timeout    time.Duration
	playFor    time.Duration
	shotEvery  time.Duration
	shotCmd    string
	windowSize [2]int
}

type probeConfig struct {
	Receiver     string `json:"receiver"`
	Token        string `json:"token"`
	MediaURL     string `json:"mediaUrl"`
	EditorPath   string `json:"editorPath"`
	EditorWaitMs int    `json:"editorWaitMs"`
	ShotSettleMs int    `json:"shotSettleMs"`
	PlayMs       int    `json:"playMs"`
}

type shotLog struct {
	mu    sync.Mutex
	files []string
	notes []string
}

func (s *shotLog) add(file string) {
	s.mu.Lock()
	defer s.mu.Unlock()
	s.files = append(s.files, file)
}

func (s *shotLog) note(text string) {
	s.mu.Lock()
	defer s.mu.Unlock()
	s.notes = append(s.notes, text)
}

func parseOptions() (options, error) {
	var opts options
	var required string
	flag.StringVar(&opts.target, "url", "", "editor URL to load (required)")
	flag.StringVar(&opts.outDir, "out", "probe-out", "directory for probe-result.json and screenshots")
	flag.StringVar(&opts.mediaURL, "media-url", "", "H.264/AAC clip for the standalone playback test (default: <origin>/probe/clip.mp4)")
	flag.StringVar(&required, "require", defaultRequired, "comma separated capabilities that must be true")
	flag.DurationVar(&opts.timeout, "timeout", 240*time.Second, "give up after this long")
	flag.DurationVar(&opts.playFor, "play", 6*time.Second, "how long the editor timeline plays")
	flag.DurationVar(&opts.shotEvery, "shot-every", 2*time.Second, "screenshot interval while the probe runs")
	flag.StringVar(&opts.shotCmd, "shot-cmd", "", "screenshot command; it receives the target png path in the PROBE_SHOT_OUT environment variable (default: per-OS tool)")
	flag.IntVar(&opts.windowSize[0], "width", 1600, "window width")
	flag.IntVar(&opts.windowSize[1], "height", 900, "window height")
	flag.Parse()
	if opts.target == "" {
		return opts, errors.New("-url is required")
	}
	parsed, err := url.Parse(opts.target)
	if err != nil || parsed.Scheme == "" || parsed.Host == "" {
		return opts, fmt.Errorf("-url %q is not an absolute URL", opts.target)
	}
	if opts.mediaURL == "" {
		opts.mediaURL = parsed.Scheme + "://" + parsed.Host + "/probe/clip.mp4"
	}
	for _, name := range strings.Split(required, ",") {
		if name = strings.TrimSpace(name); name != "" {
			opts.required = append(opts.required, name)
		}
	}
	return opts, nil
}

func takeShot(opts options, shots *shotLog, label string) {
	file, err := capture.ShotPath(opts.outDir, len(shots.files), label)
	if err != nil {
		shots.note(err.Error())
		return
	}
	cmd, err := capture.ScreenshotCommand(opts.shotCmd, file)
	if err != nil {
		shots.note(err.Error())
		return
	}
	if output, err := cmd.CombinedOutput(); err != nil {
		shots.note(fmt.Sprintf("screenshot failed: %v: %s", err, strings.TrimSpace(string(output))))
		return
	}
	shots.add(filepath.Base(file))
}

func startReceiver(token string, results chan<- map[string]any, phases chan<- string, report *capture.Report) (string, func(), error) {
	listener, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		return "", nil, err
	}
	server := &http.Server{Handler: capture.NewReceiverHandler(token, results, phases, report), ReadHeaderTimeout: 5 * time.Second}
	go func() { _ = server.Serve(listener) }()
	return "http://" + listener.Addr().String(), func() { _ = server.Shutdown(context.Background()) }, nil
}

func mergedCapabilities(result map[string]any, selftest map[string]bool) map[string]bool {
	merged := map[string]bool{}
	for k, v := range selftest {
		merged[k] = v
	}
	if caps, ok := result["capabilities"].(map[string]any); ok {
		for k, v := range caps {
			if value, isBool := v.(bool); isBool {
				merged[k] = value
			}
		}
	}
	if clip, ok := result["clip"].(map[string]any); ok {
		if value, isBool := clip["played"].(bool); isBool {
			merged["videoPlayback"] = value
		}
		if value, isBool := clip["frameUpload"].(bool); isBool {
			merged["frameUpload"] = value
		}
	}
	return merged
}

func judge(opts options, outcome capture.Outcome, report *capture.Report) int {
	selftest, detail, pageErrors := report.Snapshot()
	caps := mergedCapabilities(outcome.Result, selftest)
	statuses := capture.Classify(opts.required, caps)
	if slices.Contains(opts.required, capture.CapabilityEditorPlayback) {
		status, reason := capture.JudgeEditorPlayback(outcome.Result["editor"], caps)
		statuses[capture.CapabilityEditorPlayback] = status
		outcome.Result["editorPlaybackReason"] = reason
	}
	code := outcome.Code
	if code == capture.ExitPass {
		code = capture.CapabilityExit(statuses)
	}
	var manual []string
	for _, name := range opts.required {
		if statuses[name] == capture.StatusNeedsManual {
			manual = append(manual, name)
		}
	}
	outcome.Result["selftest"] = selftest
	outcome.Result["selftestDetail"] = detail
	outcome.Result["pageErrors"] = pageErrors
	outcome.Result["phasesSeen"] = outcome.Seen
	outcome.Result["capabilityStatus"] = statuses
	outcome.Result["needsManualRunOnRealHardware"] = manual
	outcome.Result["verdict"] = capture.VerdictName(code)
	return code
}

func writeResult(opts options, result map[string]any, shots *shotLog, code int) error {
	result["probe"] = map[string]any{
		"os":           runtime.GOOS,
		"arch":         runtime.GOARCH,
		"url":          opts.target,
		"required":     opts.required,
		"screenshots":  shots.files,
		"shotNotes":    shots.notes,
		"exitCode":     code,
		"writtenAtUtc": time.Now().UTC().Format(time.RFC3339),
	}
	encoded, err := json.MarshalIndent(result, "", "  ")
	if err != nil {
		return err
	}
	fmt.Printf("probe verdict %s (exit %d)\n", capture.VerdictName(code), code)
	fmt.Printf("probe result:\n%s\n", encoded)
	return os.WriteFile(filepath.Join(opts.outDir, "probe-result.json"), encoded, 0o644)
}

func main() {
	opts, err := parseOptions()
	if err != nil {
		fmt.Fprintln(os.Stderr, err)
		os.Exit(capture.ExitSetup)
	}
	if err := os.MkdirAll(opts.outDir, 0o755); err != nil {
		fmt.Fprintln(os.Stderr, err)
		os.Exit(capture.ExitSetup)
	}
	results := make(chan map[string]any, 1)
	phases := make(chan string, 8)
	token, err := capture.NewToken()
	if err != nil {
		fmt.Fprintln(os.Stderr, err)
		os.Exit(capture.ExitSetup)
	}
	report := capture.NewReport()
	receiver, stopReceiver, err := startReceiver(token, results, phases, report)
	if err != nil {
		fmt.Fprintln(os.Stderr, err)
		os.Exit(capture.ExitSetup)
	}
	defer stopReceiver()

	parsed, _ := url.Parse(opts.target)
	config, _ := json.Marshal(probeConfig{
		Receiver:     receiver,
		Token:        token,
		MediaURL:     opts.mediaURL,
		EditorPath:   parsed.Path,
		EditorWaitMs: 30000,
		ShotSettleMs: int(opts.shotEvery / time.Millisecond),
		PlayMs:       int(opts.playFor / time.Millisecond),
	})

	app := application.New(application.Options{Name: "local-editor-probe"})
	script := "window.__probeCfg=" + string(config) + ";" + probeScript
	window := app.Window.NewWithOptions(application.WebviewWindowOptions{
		Name:   "probe",
		Title:  "local editor probe",
		Width:  opts.windowSize[0],
		Height: opts.windowSize[1],
		URL:    receiver + "/selftest?t=" + token,
		JS:     script,
	})
	if runtime.GOOS == "windows" {
		window.OnWindowEvent(events.Windows.WebViewNavigationCompleted, func(*application.WindowEvent) {
			window.HandleMessage("wails:runtime:ready")
			window.ExecJS(script)
		})
	}

	shots := &shotLog{}
	outcome := make(chan int, 1)
	go func() {
		ticker := time.NewTicker(opts.shotEvery)
		defer ticker.Stop()
		session := capture.Session{
			Results:     results,
			Phases:      phases,
			Total:       opts.timeout,
			SelftestFor: selftestLimit,
			ScriptFor:   scriptLimit,
			Tick:        ticker.C,
			OpenEditor:  func() { window.SetURL(opts.target) },
			OnPhase: func(phase string) {
				if phase != "tick" {
					fmt.Printf("probe phase: %s\n", phase)
				}
				takeShot(opts, shots, phase)
			},
		}
		collected := session.Collect()
		takeShot(opts, shots, "final")
		result := collected.Result
		code := judge(opts, collected, report)
		if err := writeResult(opts, result, shots, code); err != nil {
			fmt.Fprintln(os.Stderr, err)
			code = capture.ExitSetup
		}
		outcome <- code
		app.Quit()
	}()

	if err := app.Run(); err != nil {
		fmt.Fprintln(os.Stderr, err)
		os.Exit(capture.ExitSetup)
	}
	select {
	case code := <-outcome:
		os.Exit(code)
	default:
		os.Exit(capture.ExitSetup)
	}
}
