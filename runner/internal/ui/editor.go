package ui

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net/http"
	"net/url"
	"os"
	"path/filepath"
	"runtime"
	"strings"
	"sync"
	"sync/atomic"
	"time"
)

const (
	CodeNoProject      = "no_project"
	CodeNoTimeline     = "no_timeline"
	CodeBootstrapFail  = "bootstrap_failed"
	CodeEngineNotReady = "engine_not_ready"
	CodeEngineAnswer   = "engine_answer_invalid"
	CodeEditorWindowOS = "editor_window_unsupported"

	ActionOpenEditor       = "open-editor"
	ActionOpenEngineFolder = "open-engine-folder"

	bootstrapCodePath = "/api/public/v1/ui/bootstrap-code"
	bootstrapPath     = "/app/bootstrap"
	editorPath        = "/app/editor/local/"
	maxAnswerBytes    = 1 << 20
	notFoundDetail    = "status 404"
)

type EditorLauncher struct {
	Engine *Engine
	Client *http.Client
	Memory TimelineMemory

	busy atomic.Bool
}

func NewEditorLauncher(engine *Engine) *EditorLauncher {
	return &EditorLauncher{Engine: engine, Client: &http.Client{Timeout: 10 * time.Second}, Memory: NewFileTimelineMemory()}
}

func (l *EditorLauncher) LaunchURL(ctx context.Context) (string, error) {
	origin := l.Engine.Origin()
	token, ok := l.Engine.Token()
	if !ok || origin == "" {
		return "", engineErr(CodeEngineNotReady, string(l.Engine.State().Status))
	}
	projectID, err := l.firstProject(ctx, origin, token)
	if err != nil {
		return "", err
	}
	timelineID, err := l.firstTimeline(ctx, origin, token, projectID)
	if err != nil {
		return "", err
	}
	next := editorPath + "?project=" + url.QueryEscape(projectID) + "&timeline=" + url.QueryEscape(timelineID)
	code, err := l.mintCode(ctx, origin, token)
	if err != nil {
		return "", err
	}
	return origin + bootstrapPath + "?code=" + url.QueryEscape(code) + "&next=" + url.QueryEscape(next), nil
}

func (l *EditorLauncher) mintCode(ctx context.Context, origin, token string) (string, error) {
	req, err := http.NewRequestWithContext(ctx, http.MethodPost, origin+bootstrapCodePath, nil)
	if err != nil {
		return "", engineErr(CodeBootstrapFail, "request")
	}
	req.Header.Set("Authorization", "Bearer "+token)
	var out struct {
		Code string `json:"code"`
	}
	if err := l.doJSON(req, &out, CodeBootstrapFail); err != nil {
		return "", err
	}
	if out.Code == "" {
		return "", engineErr(CodeBootstrapFail, "the engine returned no code")
	}
	return out.Code, nil
}

func (l *EditorLauncher) firstProject(ctx context.Context, origin, token string) (string, error) {
	req, err := http.NewRequestWithContext(ctx, http.MethodGet, origin+"/api/public/v1/projects", nil)
	if err != nil {
		return "", engineErr(CodeEngineAnswer, "request")
	}
	req.Header.Set("Authorization", "Bearer "+token)
	var raw json.RawMessage
	if err := l.doJSON(req, &raw, CodeEngineAnswer); err != nil {
		return "", err
	}
	id := firstID(raw, "items", "projects", "data")
	if id == "" {
		return "", engineErr(CodeNoProject, "add a project folder under the ReelBolt folder")
	}
	return id, nil
}

func (l *EditorLauncher) firstTimeline(ctx context.Context, origin, token, projectID string) (string, error) {
	base := origin + "/api/public/v1/projects/" + url.PathEscape(projectID) + "/timelines"
	if remembered := l.Memory.Get(projectID); remembered != "" {
		req, err := http.NewRequestWithContext(ctx, http.MethodGet, base+"/"+url.PathEscape(remembered), nil)
		if err == nil {
			req.Header.Set("Authorization", "Bearer "+token)
			var doc json.RawMessage
			err := l.doJSON(req, &doc, CodeEngineAnswer)
			if err == nil {
				return remembered, nil
			}
			if !isNotFound(err) {
				return "", err
			}
		}
	}
	req, err := http.NewRequestWithContext(ctx, http.MethodPost, base, strings.NewReader(`{"name":"Timeline 1"}`))
	if err != nil {
		return "", engineErr(CodeEngineAnswer, "request")
	}
	req.Header.Set("Authorization", "Bearer "+token)
	req.Header.Set("Content-Type", "application/json")
	var created struct {
		ID string `json:"id"`
	}
	if err := l.doJSONStatus(l.Client, req, &created, CodeEngineAnswer, http.StatusCreated); err != nil {
		return "", err
	}
	if created.ID == "" {
		return "", engineErr(CodeNoTimeline, "the engine created no timeline")
	}
	l.Memory.Set(projectID, created.ID)
	return created.ID, nil
}

func isNotFound(err error) bool {
	var ee *EngineError
	return errors.As(err, &ee) && ee.Detail == notFoundDetail
}

func (l *EditorLauncher) doJSON(req *http.Request, out any, code string) error {
	return l.doJSONWith(l.Client, req, out, code)
}

func (l *EditorLauncher) doJSONWith(client *http.Client, req *http.Request, out any, code string) error {
	return l.doJSONStatus(client, req, out, code, http.StatusOK)
}

func (l *EditorLauncher) doJSONStatus(client *http.Client, req *http.Request, out any, code string, want int) error {
	resp, err := client.Do(req)
	if err != nil {
		return engineErr(code, "the engine did not answer")
	}
	defer resp.Body.Close()
	body, err := io.ReadAll(io.LimitReader(resp.Body, maxAnswerBytes))
	if err != nil {
		return engineErr(code, "the answer could not be read")
	}
	if resp.StatusCode == http.StatusNotFound {
		return engineErr(code, notFoundDetail)
	}
	if resp.StatusCode != want {
		return engineErr(code, fmt.Sprintf("status %d", resp.StatusCode))
	}
	if json.Unmarshal(body, out) != nil {
		return engineErr(code, "the answer is not JSON")
	}
	return nil
}

func firstID(raw json.RawMessage, wrappers ...string) string {
	var list []struct {
		ID string `json:"id"`
	}
	if json.Unmarshal(raw, &list) == nil {
		if len(list) > 0 {
			return list[0].ID
		}
		return ""
	}
	var obj map[string]json.RawMessage
	if json.Unmarshal(raw, &obj) != nil {
		return ""
	}
	for _, w := range wrappers {
		if inner, ok := obj[w]; ok && json.Unmarshal(inner, &list) == nil && len(list) > 0 {
			return list[0].ID
		}
	}
	return ""
}

func NavigationAllowed(engineOrigin, target string) bool {
	eo, err := url.Parse(engineOrigin)
	if err != nil || eo.Host == "" {
		return false
	}
	t, err := url.Parse(target)
	if err != nil || t.User != nil {
		return false
	}
	return strings.EqualFold(t.Scheme, eo.Scheme) && strings.EqualFold(t.Host, eo.Host)
}

type EngineMenuItem struct {
	ID      string
	Label   string
	Enabled bool
}

func EditorWindowSupported(goos string, windowsHost bool) bool {
	return goos != "windows" || windowsHost
}

func EditorWindowRefusal(goos string, windowsHost bool) error {
	if EditorWindowSupported(goos, windowsHost) {
		return nil
	}
	return engineErr(CodeEditorWindowOS, "the editor window is not available on "+goos)
}

func EngineMenu(e *Engine) []EngineMenuItem { return EngineMenuFor(e, runtime.GOOS) }

func EngineMenuFor(e *Engine, goos string) []EngineMenuItem {
	canOpen := e.State().Status != EngineStarting
	items := []EngineMenuItem{}
	if EditorWindowSupported(goos, e.cfg.WindowsEditorHost) {
		items = append(items, EngineMenuItem{ID: ActionOpenEditor, Label: "Open editor", Enabled: canOpen})
	}
	return append(items,
		EngineMenuItem{ID: ActionOpenEngineFolder, Label: "Open folder", Enabled: e.cfg.Root != ""},
		EngineMenuItem{Label: "Engine: " + e.StatusLine()},
	)
}

type EditorControl struct {
	Engine  *Engine
	Open    func()
	Opening func() bool
}

type EditorView struct {
	Enabled bool   `json:"enabled"`
	Status  string `json:"status"`
	Reason  string `json:"reason,omitempty"`
}

const (
	reasonEditorStarting = "The editor engine is still starting."
	reasonEditorOpening  = "The editor is already opening."
	reasonEditorMissing  = "The editor is not available in this window."
)

func EditorViewFor(e *Engine, goos string, opening bool) EditorView {
	v := EditorView{Enabled: true, Status: e.StatusLine()}
	refuse := func(reason string) EditorView {
		v.Enabled, v.Reason = false, reason
		return v
	}
	if err := EditorWindowRefusal(goos, e.cfg.WindowsEditorHost); err != nil {
		_, message := DescribeError(err)
		return refuse(message)
	}
	if opening {
		return refuse(reasonEditorOpening)
	}
	if e.State().Status == EngineStarting {
		return refuse(reasonEditorStarting)
	}
	if code := e.failureCode(); code != "" {
		_, v.Reason = DescribeError(engineErr(code, ""))
	}
	return v
}

func (l *EditorLauncher) Opening() bool { return l.busy.Load() }

func (e *Engine) Root() string { return e.cfg.Root }

func DefaultEngineRoot() string {
	if v := os.Getenv("REELBOLT_ROOT"); v != "" {
		return v
	}
	home, err := os.UserHomeDir()
	if err != nil {
		return ""
	}
	return filepath.Join(home, "ReelBolt")
}

func OpenInSystem(target string) error { return openURLInBrowser(target) }

func ValidEditorLaunchURL(raw string) bool {
	u, err := url.Parse(raw)
	if err != nil || !loopbackURL(u.Scheme+"://"+u.Host) {
		return false
	}
	return u.Path == bootstrapPath && u.Fragment == ""
}

func (l *EditorLauncher) Open(ctx context.Context, spawn func(string) error) error {
	if !l.busy.CompareAndSwap(false, true) {
		return nil
	}
	defer l.busy.Store(false)
	l.Engine.clearReport()
	if err := EditorWindowRefusal(runtime.GOOS, l.Engine.cfg.WindowsEditorHost); err != nil {
		l.Engine.Report(ErrorCode(err))
		return err
	}
	fail := func(err error) error {
		l.Engine.Report(ErrorCode(err))
		return err
	}
	if l.Engine.State().Status != EngineReady {
		if err := l.Engine.Start(ctx); err != nil {
			return fail(err)
		}
	}
	target, err := l.LaunchURL(ctx)
	if err != nil {
		return fail(err)
	}
	if err := spawn(target); err != nil {
		return fail(engineErr(CodeWindowStartFailed, "the editor window could not start"))
	}
	return nil
}

const CodeWindowStartFailed = "window_start_failed"

func ErrorCode(err error) string {
	var ee *EngineError
	if errors.As(err, &ee) {
		return ee.Code
	}
	return "unknown_error"
}

var errorMessages = map[string]string{
	CodeEnginePathMissing: "The ReelBolt engine is not set up. Set REELBOLT_ENGINE_PATH to the engine program.",
	CodeEngineNotFound:    "The ReelBolt engine program was not found at the configured path.",
	CodeUIDirMissing:      "The editor files are not set up. Set REELBOLT_EDITOR_UI_DIR to the exported editor folder.",
	CodeUIDirNotFound:     "The editor files were not found at the configured folder.",
	CodeUIDirIncomplete:   "The editor folder has no editor page. Reinstall the runner or set REELBOLT_EDITOR_UI_DIR to the exported editor folder.",
	CodeEngineStartFailed: "The ReelBolt engine could not be started.",
	CodeHandshakeTimeout:  "The ReelBolt engine did not report that it was ready in time.",
	CodeHandshakeInvalid:  "The ReelBolt engine started but its answer could not be understood.",
	CodeEngineExited:      "The ReelBolt engine stopped unexpectedly.",
	CodeEngineNoHandshake: "The ReelBolt engine closed without saying it was ready.",
	CodeEngineWithoutUI:   "A ReelBolt engine is already running without the editor. Stop it and try again.",
	CodeEngineStaleConfig: "A ReelBolt engine from an earlier session is still running with its old settings. Stop it and try again.",
	CodeNoProject:         "There is no project yet. Add a project folder inside your ReelBolt folder.",
	CodeNoTimeline:        "This project has no timeline yet. Create one first.",
	CodeBootstrapFail:     "The engine did not let the editor window start a session.",
	CodeEngineNotReady:    "The ReelBolt engine is not ready.",
	CodeEngineAnswer:      "The ReelBolt engine gave an answer the app could not use.",
	CodeWindowStartFailed: "The editor window could not be opened.",
	CodeEditorWindowOS:    "The editor window is not available on this system yet.",
}

func DescribeError(err error) (code, message string) {
	code = ErrorCode(err)
	message, ok := errorMessages[code]
	if !ok {
		message = "Something went wrong opening the editor."
	}
	return code, message
}

type TimelineMemory interface {
	Get(projectID string) string
	Set(projectID, timelineID string)
}

type fileTimelineMemory struct {
	mu   sync.Mutex
	path string
}

func NewFileTimelineMemory() TimelineMemory {
	dir, err := os.UserCacheDir()
	if err != nil {
		return &fileTimelineMemory{}
	}
	return &fileTimelineMemory{path: filepath.Join(dir, "reelbolt", "editor-timelines.json")}
}

func (m *fileTimelineMemory) load() map[string]string {
	out := map[string]string{}
	if m.path == "" {
		return out
	}
	if raw, err := os.ReadFile(m.path); err == nil {
		_ = json.Unmarshal(raw, &out)
	}
	return out
}

func (m *fileTimelineMemory) Get(projectID string) string {
	m.mu.Lock()
	defer m.mu.Unlock()
	return m.load()[projectID]
}

func (m *fileTimelineMemory) Set(projectID, timelineID string) {
	m.mu.Lock()
	defer m.mu.Unlock()
	if m.path == "" {
		return
	}
	all := m.load()
	all[projectID] = timelineID
	raw, _ := json.Marshal(all)
	if os.MkdirAll(filepath.Dir(m.path), 0o700) == nil {
		_ = os.WriteFile(m.path, raw, 0o600)
	}
}
