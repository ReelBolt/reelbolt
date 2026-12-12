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
	"strings"
	"sync"
	"time"

	"github.com/ReelBolt/reelbolt/tools/local-editor-probe/internal/capture"
	"github.com/wailsapp/wails/v3/pkg/application"
)

//go:embed probe.js
var probeScript string

const (
	exitMissingCapability = 1
	exitTimeout           = 2
	exitSetup             = 3
	defaultRequired       = "webgl2,videoDecoderH264,audioDecoderAAC,mediaSource,videoPlayback,frameUpload"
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
	flag.DurationVar(&opts.timeout, "timeout", 120*time.Second, "give up after this long")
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

func startReceiver(token string, results chan<- map[string]any, phases chan<- string) (string, func(), error) {
	listener, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		return "", nil, err
	}
	server := &http.Server{Handler: capture.NewReceiverHandler(token, results, phases), ReadHeaderTimeout: 5 * time.Second}
	go func() { _ = server.Serve(listener) }()
	return "http://" + listener.Addr().String(), func() { _ = server.Shutdown(context.Background()) }, nil
}

func missingCapabilities(result map[string]any, required []string) []string {
	flat := map[string]any{}
	if caps, ok := result["capabilities"].(map[string]any); ok {
		for k, v := range caps {
			flat[k] = v
		}
	}
	if clip, ok := result["clip"].(map[string]any); ok {
		flat["videoPlayback"] = clip["played"]
		flat["frameUpload"] = clip["frameUpload"]
	}
	var missing []string
	for _, name := range required {
		if value, _ := flat[name].(bool); !value {
			missing = append(missing, name)
		}
	}
	return missing
}

func collect(opts options, results <-chan map[string]any, phases <-chan string, shots *shotLog) (map[string]any, int) {
	ticker := time.NewTicker(opts.shotEvery)
	defer ticker.Stop()
	deadline := time.After(opts.timeout)
	var seen []string
	for {
		select {
		case result := <-results:
			takeShot(opts, shots, "final")
			if len(missingCapabilities(result, opts.required)) > 0 {
				return result, exitMissingCapability
			}
			return result, 0
		case phase := <-phases:
			seen = append(seen, phase)
			fmt.Printf("probe phase: %s\n", phase)
			takeShot(opts, shots, phase)
		case <-ticker.C:
			takeShot(opts, shots, "tick")
		case <-deadline:
			return map[string]any{"error": "timed out before the page reported a result", "phasesSeen": seen}, exitTimeout
		}
	}
}

func writeResult(opts options, result map[string]any, shots *shotLog, code int) error {
	result["probe"] = map[string]any{
		"os":           runtime.GOOS,
		"arch":         runtime.GOARCH,
		"url":          opts.target,
		"required":     opts.required,
		"missing":      missingCapabilities(result, opts.required),
		"screenshots":  shots.files,
		"shotNotes":    shots.notes,
		"exitCode":     code,
		"writtenAtUtc": time.Now().UTC().Format(time.RFC3339),
	}
	encoded, err := json.MarshalIndent(result, "", "  ")
	if err != nil {
		return err
	}
	fmt.Printf("probe exit code %d, missing %v\n", code, missingCapabilities(result, opts.required))
	fmt.Printf("probe result:\n%s\n", encoded)
	return os.WriteFile(filepath.Join(opts.outDir, "probe-result.json"), encoded, 0o644)
}

func main() {
	opts, err := parseOptions()
	if err != nil {
		fmt.Fprintln(os.Stderr, err)
		os.Exit(exitSetup)
	}
	if err := os.MkdirAll(opts.outDir, 0o755); err != nil {
		fmt.Fprintln(os.Stderr, err)
		os.Exit(exitSetup)
	}
	results := make(chan map[string]any, 1)
	phases := make(chan string, 8)
	token, err := capture.NewToken()
	if err != nil {
		fmt.Fprintln(os.Stderr, err)
		os.Exit(exitSetup)
	}
	receiver, stopReceiver, err := startReceiver(token, results, phases)
	if err != nil {
		fmt.Fprintln(os.Stderr, err)
		os.Exit(exitSetup)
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
	app.Window.NewWithOptions(application.WebviewWindowOptions{
		Name:   "probe",
		Title:  "local editor probe",
		Width:  opts.windowSize[0],
		Height: opts.windowSize[1],
		URL:    opts.target,
		JS:     "window.__probeCfg=" + string(config) + ";" + probeScript,
	})

	shots := &shotLog{}
	outcome := make(chan int, 1)
	go func() {
		result, code := collect(opts, results, phases, shots)
		if err := writeResult(opts, result, shots, code); err != nil {
			fmt.Fprintln(os.Stderr, err)
			code = exitSetup
		}
		outcome <- code
		app.Quit()
	}()

	if err := app.Run(); err != nil {
		fmt.Fprintln(os.Stderr, err)
		os.Exit(exitSetup)
	}
	select {
	case code := <-outcome:
		os.Exit(code)
	default:
		os.Exit(exitSetup)
	}
}
