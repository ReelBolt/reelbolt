package ui

import (
	"bufio"
	"context"
	"crypto/hmac"
	"crypto/rand"
	"crypto/sha256"
	"encoding/base64"
	"encoding/hex"
	"encoding/json"
	"fmt"
	"io"
	"net/http"
	"net/netip"
	"net/url"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"strings"
	"sync"
	"time"
)

var stopGrace = 5 * time.Second

const (
	CodeEngineNoHandshake = "engine_no_handshake"
	CodeEngineWithoutUI   = "engine_without_ui"
	CodeEngineStaleConfig = "engine_stale_config"
)

const (
	EnginePathEnv  = "REELBOLT_ENGINE_PATH"
	EditorUIDirEnv = "REELBOLT_EDITOR_UI_DIR"

	CookieName = "reelbolt_engine_token"

	defaultHandshakeTimeout = 20 * time.Second
	reuseProbeTimeout       = 2 * time.Second
)

type EngineStatus string

const (
	EngineStarting EngineStatus = "starting"
	EngineReady    EngineStatus = "ready"
	EngineStopped  EngineStatus = "stopped"
)

const (
	CodeEnginePathMissing = "engine_path_missing"
	CodeEngineNotFound    = "engine_not_found"
	CodeUIDirMissing      = "ui_dir_missing"
	CodeUIDirNotFound     = "ui_dir_not_found"
	CodeUIDirIncomplete   = "ui_dir_incomplete"
	CodeEngineStartFailed = "engine_start_failed"
	CodeHandshakeTimeout  = "handshake_timeout"
	CodeHandshakeInvalid  = "handshake_invalid"
	CodeEngineExited      = "engine_exited"
)

type EngineError struct {
	Code   string
	Detail string
}

func (e *EngineError) Error() string {
	if e.Detail == "" {
		return e.Code
	}
	return e.Code + ": " + e.Detail
}

func engineErr(code, detail string) *EngineError { return &EngineError{Code: code, Detail: detail} }

func FailedStatus(code string) EngineStatus { return EngineStatus("failed:" + code) }

type EngineState struct {
	Status EngineStatus
	URL    string
	Reused bool
}

type Handshake struct {
	URL   string `json:"url"`
	Token string `json:"token"`
	PID   int    `json:"pid"`
}

func (h Handshake) valid() bool {
	u, err := url.Parse(h.URL)
	return err == nil && u.Scheme == "http" && u.Host != "" && h.Token != "" && h.PID > 0
}

func UICookieValue(token string) string {
	mac := hmac.New(sha256.New, []byte(token))
	mac.Write([]byte("ui-cookie"))
	return base64.RawURLEncoding.EncodeToString(mac.Sum(nil))
}

type EngineConfig struct {
	EnginePath        string
	UIDir             string
	Root              string
	HandshakeTimeout  time.Duration
	Client            *http.Client
	Args              []string
	Env               []string
	EnvFunc           func() TranscriptionLaunch
	PIDAlive          func(pid int) bool
	PIDRunsEngine     func(pid int, enginePath string) bool
	OnState           func(EngineState)
	WindowsEditorHost bool
}

func EngineConfigFromEnv(root string) EngineConfig {
	exe, _ := os.Executable()
	return engineConfigFrom(root, exe, runtime.GOOS, os.Getenv)
}

func engineConfigFrom(root, executable, goos string, getenv func(string) string) EngineConfig {
	cfg := EngineConfig{
		EnginePath: getenv(EnginePathEnv),
		UIDir:      getenv(EditorUIDirEnv),
		Root:       root,
		EnvFunc:    defaultTranscriptionEnv,
	}
	if executable == "" {
		return cfg
	}
	dir := filepath.Dir(executable)
	if cfg.EnginePath == "" {
		name := "reelbolt-engine"
		if goos == "windows" {
			name += ".exe"
		}
		if st, err := os.Stat(filepath.Join(dir, name)); err == nil && st.Mode().IsRegular() {
			cfg.EnginePath = filepath.Join(dir, name)
		}
	}
	if cfg.UIDir == "" {
		if st, err := os.Stat(filepath.Join(dir, "editor-ui")); err == nil && st.IsDir() {
			cfg.UIDir = filepath.Join(dir, "editor-ui")
		}
	}
	return cfg
}

type Engine struct {
	cfg EngineConfig

	mu       sync.Mutex
	state    EngineState
	err      *EngineError
	reported string
	hs       Handshake
	cmd      *exec.Cmd
	done     chan struct{}
}

func NewEngine(cfg EngineConfig) *Engine {
	if cfg.HandshakeTimeout <= 0 {
		cfg.HandshakeTimeout = defaultHandshakeTimeout
	}
	if cfg.Client == nil {
		cfg.Client = &http.Client{Timeout: reuseProbeTimeout}
	}
	if cfg.PIDAlive == nil {
		cfg.PIDAlive = pidAlive
	}
	if cfg.PIDRunsEngine == nil {
		cfg.PIDRunsEngine = pidRunsBinary
	}
	return &Engine{cfg: cfg, state: EngineState{Status: EngineStopped}}
}

func (e *Engine) State() EngineState {
	e.mu.Lock()
	defer e.mu.Unlock()
	return e.state
}

func (e *Engine) Err() *EngineError {
	e.mu.Lock()
	defer e.mu.Unlock()
	return e.err
}

func (e *Engine) Origin() string { return e.State().URL }

func (e *Engine) UICookie() (string, bool) {
	e.mu.Lock()
	defer e.mu.Unlock()
	if e.state.Status != EngineReady {
		return "", false
	}
	return UICookieValue(e.hs.Token), true
}

func (e *Engine) Token() (string, bool) {
	e.mu.Lock()
	defer e.mu.Unlock()
	if e.state.Status != EngineReady {
		return "", false
	}
	return e.hs.Token, true
}

func (e *Engine) set(s EngineState, err *EngineError) {
	e.mu.Lock()
	e.state = s
	e.err = err
	cb := e.cfg.OnState
	e.mu.Unlock()
	if cb != nil {
		cb(s)
	}
}

func (e *Engine) fail(err *EngineError) error {
	e.set(EngineState{Status: FailedStatus(err.Code)}, err)
	return err
}

func (e *Engine) preflight() *EngineError {
	if strings.TrimSpace(e.cfg.EnginePath) == "" {
		return engineErr(CodeEnginePathMissing, "set "+EnginePathEnv)
	}
	if st, err := os.Stat(e.cfg.EnginePath); err != nil || st.IsDir() {
		return engineErr(CodeEngineNotFound, e.cfg.EnginePath)
	}
	if strings.TrimSpace(e.cfg.UIDir) == "" {
		return engineErr(CodeUIDirMissing, "set "+EditorUIDirEnv)
	}
	if st, err := os.Stat(e.cfg.UIDir); err != nil || !st.IsDir() {
		return engineErr(CodeUIDirNotFound, e.cfg.UIDir)
	}
	if st, err := os.Stat(filepath.Join(e.cfg.UIDir, "editor", "local", "index.html")); err != nil || !st.Mode().IsRegular() {
		return engineErr(CodeUIDirIncomplete, e.cfg.UIDir)
	}
	return nil
}

func (e *Engine) Start(ctx context.Context) error {
	e.mu.Lock()
	if e.state.Status == EngineStarting || e.state.Status == EngineReady {
		e.mu.Unlock()
		return nil
	}
	e.mu.Unlock()
	e.set(EngineState{Status: EngineStarting}, nil)

	if hs, ok := e.reusable(ctx); ok {
		if e.cfg.EnvFunc != nil {
			return e.fail(engineErr(CodeEngineStaleConfig, "a running engine was started with an earlier configuration; stop it and try again"))
		}
		if !e.servesUI(ctx, hs) {
			return e.fail(engineErr(CodeEngineWithoutUI, "a running engine was started without the editor; stop it and try again"))
		}
		e.mu.Lock()
		e.hs = hs
		e.mu.Unlock()
		e.set(EngineState{Status: EngineReady, URL: hs.URL, Reused: true}, nil)
		return nil
	}
	if perr := e.preflight(); perr != nil {
		return e.fail(perr)
	}
	return e.spawn(ctx)
}

func withoutTranscriptionEnv(env []string) []string {
	out := make([]string, 0, len(env))
	for _, kv := range env {
		if strings.HasPrefix(kv, "REELBOLT_TRANSCRIPTION_") || strings.HasPrefix(kv, "REELBOLT_AI_") {
			continue
		}
		out = append(out, kv)
	}
	return out
}

func (e *Engine) spawn(ctx context.Context) error {
	args := []string{"serve", "--root", e.cfg.Root, "--ui", e.cfg.UIDir, "--port", "0"}
	args = append(args, e.cfg.Args...)
	cmd := exec.CommandContext(context.WithoutCancel(ctx), e.cfg.EnginePath, args...)
	cmd.Env = append(withoutTranscriptionEnv(os.Environ()), e.cfg.Env...)
	var key string
	var launch TranscriptionLaunch
	if e.cfg.EnvFunc != nil {
		launch = e.cfg.EnvFunc()
		cmd.Env = append(cmd.Env, launch.Env...)
		key = launch.Key
	}
	closeLaunch := func() {
		if launch.Close != nil {
			launch.Close()
		}
	}
	stdinLine := ""
	if key != "" {
		stdinLine = key + "\n"
	}
	if launch.Config != nil {
		line, err := launch.Config.line()
		if err != nil {
			closeLaunch()
			return e.fail(engineErr(CodeEngineStartFailed, err.Error()))
		}
		cmd.Env = append(cmd.Env, envAIConfigStdin+"=1")
		stdinLine = line
	}
	var stdin io.WriteCloser
	if stdinLine != "" {
		pipe, err := cmd.StdinPipe()
		if err != nil {
			closeLaunch()
			return e.fail(engineErr(CodeEngineStartFailed, err.Error()))
		}
		stdin = pipe
	}
	stdout, w, err := os.Pipe()
	if err != nil {
		closeLaunch()
		return e.fail(engineErr(CodeEngineStartFailed, err.Error()))
	}
	cmd.Stdout = w
	if err := cmd.Start(); err != nil {
		stdout.Close()
		w.Close()
		closeLaunch()
		return e.fail(engineErr(CodeEngineStartFailed, err.Error()))
	}
	w.Close()
	if stdin != nil {
		_, _ = io.WriteString(stdin, stdinLine)
		_ = stdin.Close()
	}
	done := make(chan struct{})
	e.mu.Lock()
	e.cmd = cmd
	e.done = done
	e.mu.Unlock()
	handshaken := false
	defer func() {
		if handshaken {
			return
		}
		e.mu.Lock()
		e.cmd = nil
		e.mu.Unlock()
		close(done)
	}()

	lines := make(chan string, 1)
	go func() {
		sc := bufio.NewScanner(stdout)
		sc.Buffer(make([]byte, 0, 4096), 64*1024)
		if sc.Scan() {
			lines <- sc.Text()
		}
		close(lines)
		for sc.Scan() {
		}
		stdout.Close()
	}()

	waitErr := make(chan error, 1)
	go func() {
		err := cmd.Wait()
		closeLaunch()
		waitErr <- err
	}()

	timer := time.NewTimer(e.cfg.HandshakeTimeout)
	defer timer.Stop()

	var first string
	var got bool
	select {
	case first, got = <-lines:
	case <-timer.C:
		e.kill(cmd, waitErr)
		return e.fail(engineErr(CodeHandshakeTimeout, e.cfg.HandshakeTimeout.String()))
	case <-ctx.Done():
		e.kill(cmd, waitErr)
		return e.fail(engineErr(CodeHandshakeTimeout, ctx.Err().Error()))
	}
	if !got {
		select {
		case <-waitErr:
			return e.fail(engineErr(CodeEngineExited, "before the handshake line"))
		case <-time.After(stopGrace):
			e.kill(cmd, waitErr)
			return e.fail(engineErr(CodeEngineNoHandshake, "the engine closed its output without a handshake line"))
		}
	}
	var hs Handshake
	if err := json.Unmarshal([]byte(first), &hs); err != nil || !hs.valid() {
		e.kill(cmd, waitErr)
		return e.fail(engineErr(CodeHandshakeInvalid, "the first line is not {url,token,pid}"))
	}
	e.mu.Lock()
	e.hs = hs
	e.mu.Unlock()
	handshaken = true
	e.set(EngineState{Status: EngineReady, URL: hs.URL}, nil)

	go func() {
		err := <-waitErr
		close(done)
		e.mu.Lock()
		stopping := e.cmd == nil
		e.mu.Unlock()
		if stopping {
			return
		}
		detail := "process ended"
		if err != nil {
			detail = err.Error()
		}
		_ = e.fail(engineErr(CodeEngineExited, detail))
	}()
	return nil
}

func (e *Engine) kill(cmd *exec.Cmd, waitErr chan error) {
	_ = cmd.Process.Kill()
	select {
	case <-waitErr:
	case <-time.After(stopGrace):
	}
	e.mu.Lock()
	e.cmd = nil
	e.mu.Unlock()
}

func (e *Engine) Stop() {
	e.mu.Lock()
	cmd := e.cmd
	done := e.done
	e.cmd = nil
	e.mu.Unlock()
	if cmd != nil && cmd.Process != nil {
		interrupt(cmd.Process)
		select {
		case <-done:
		case <-time.After(stopGrace):
			_ = cmd.Process.Kill()
			select {
			case <-done:
			case <-time.After(stopGrace):
			}
		}
	}
	e.set(EngineState{Status: EngineStopped}, nil)
}

func (e *Engine) reusable(ctx context.Context) (Handshake, bool) {
	if e.cfg.Root == "" {
		return Handshake{}, false
	}
	path := filepath.Join(e.cfg.Root, ".reelbolt", "engine.json")
	raw, ok := readTrustedHandshake(path)
	if !ok {
		return Handshake{}, false
	}
	var hs Handshake
	if json.Unmarshal(raw, &hs) != nil || !hs.valid() {
		return Handshake{}, false
	}
	if !loopbackURL(hs.URL) {
		return Handshake{}, false
	}
	if !e.cfg.PIDAlive(hs.PID) || !e.cfg.PIDRunsEngine(hs.PID, e.cfg.EnginePath) {
		return Handshake{}, false
	}
	if !e.answers(ctx, hs) {
		return Handshake{}, false
	}
	return hs, true
}

func (e *Engine) servesUI(ctx context.Context, hs Handshake) bool {
	req, err := http.NewRequestWithContext(ctx, http.MethodGet, strings.TrimRight(hs.URL, "/")+bootstrapPath, nil)
	if err != nil {
		return false
	}
	client := *e.cfg.Client
	client.CheckRedirect = func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse }
	resp, err := client.Do(req)
	if err != nil {
		return false
	}
	resp.Body.Close()
	return resp.StatusCode != http.StatusNotFound
}

func loopbackURL(raw string) bool {
	u, err := url.Parse(raw)
	if err != nil || u.Scheme != "http" || u.User != nil || u.Port() == "" {
		return false
	}
	addr, err := netip.ParseAddr(u.Hostname())
	return err == nil && addr.IsLoopback() && (addr == netip.MustParseAddr("127.0.0.1") || addr == netip.IPv6Loopback())
}

func (e *Engine) answers(ctx context.Context, hs Handshake) bool {
	nonce := make([]byte, 32)
	if _, err := rand.Read(nonce); err != nil {
		return false
	}
	challenge := base64.RawURLEncoding.EncodeToString(nonce)
	req, err := http.NewRequestWithContext(ctx, http.MethodGet, strings.TrimRight(hs.URL, "/")+"/api/public/v1/openapi.json", nil)
	if err != nil {
		return false
	}
	req.Header.Set("X-ReelBolt-Challenge", challenge)
	resp, err := e.cfg.Client.Do(req)
	if err != nil {
		return false
	}
	defer resp.Body.Close()
	if resp.StatusCode != http.StatusOK {
		return false
	}
	mac := hmac.New(sha256.New, []byte(hs.Token))
	mac.Write([]byte(challenge))
	want := hex.EncodeToString(mac.Sum(nil))
	return hmac.Equal([]byte(resp.Header.Get("X-ReelBolt-Engine")), []byte(want))
}

func (e *Engine) StatusLine() string {
	st := e.State()
	e.mu.Lock()
	reported := e.reported
	e.mu.Unlock()
	if reported != "" && !strings.HasSuffix(string(st.Status), reported) {
		return fmt.Sprintf("%s (%s)", st.Status, reported)
	}
	if err := e.Err(); err != nil {
		return fmt.Sprintf("%s (%s)", st.Status, err.Code)
	}
	return string(st.Status)
}

func (e *Engine) failureCode() string {
	e.mu.Lock()
	reported := e.reported
	e.mu.Unlock()
	if reported != "" {
		return reported
	}
	if err := e.Err(); err != nil {
		return err.Code
	}
	return ""
}

func (e *Engine) Report(code string) {
	e.mu.Lock()
	e.reported = code
	st := e.state
	cb := e.cfg.OnState
	e.mu.Unlock()
	if cb != nil {
		cb(st)
	}
}

func (e *Engine) clearReport() {
	e.mu.Lock()
	e.reported = ""
	e.mu.Unlock()
}
