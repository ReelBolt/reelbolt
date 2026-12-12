package ui

import (
	"errors"
	"net/http"
	"net/http/httptest"
	"runtime"
	"strings"
	"testing"
	"time"
)

type fakeEditorEngine struct {
	codes     int
	projects  string
	timelines string
	existing  string
	consumed  map[string]bool
	lookup    int
	creates   int
}

func (f *fakeEditorEngine) handler() http.Handler {
	mux := http.NewServeMux()
	auth := func(w http.ResponseWriter, r *http.Request) bool {
		if r.Header.Get("Authorization") != "Bearer tok" {
			http.Error(w, `{"code":"unauthorized"}`, http.StatusUnauthorized)
			return false
		}
		return true
	}
	mux.HandleFunc("POST /api/public/v1/ui/bootstrap-code", func(w http.ResponseWriter, r *http.Request) {
		if !auth(w, r) {
			return
		}
		f.codes++
		_, _ = w.Write([]byte(`{"code":"code-` + string(rune('0'+f.codes)) + `","expiresInSeconds":10}`))
	})
	mux.HandleFunc("GET /api/public/v1/projects", func(w http.ResponseWriter, r *http.Request) {
		if auth(w, r) {
			_, _ = w.Write([]byte(f.projects))
		}
	})
	mux.HandleFunc("GET /app/bootstrap", func(w http.ResponseWriter, r *http.Request) {
		code := r.URL.Query().Get("code")
		if f.consumed[code] || !strings.HasPrefix(code, "code-") {
			http.Error(w, `{"code":"invalid_bootstrap_code"}`, http.StatusUnauthorized)
			return
		}
		f.consumed[code] = true
		http.SetCookie(w, &http.Cookie{Name: CookieName, Value: UICookieValue("tok"), Path: "/", HttpOnly: true})
		http.Redirect(w, r, r.URL.Query().Get("next"), http.StatusFound)
	})
	mux.HandleFunc("POST /api/public/v1/projects/{p}/timelines", func(w http.ResponseWriter, r *http.Request) {
		if !auth(w, r) {
			return
		}
		f.creates++
		if f.timelines == "" {
			http.Error(w, `{}`, http.StatusInternalServerError)
			return
		}
		w.WriteHeader(http.StatusCreated)
		_, _ = w.Write([]byte(`{"id":"` + f.timelines + `"}`))
	})
	mux.HandleFunc("GET /api/public/v1/projects/{p}/timelines/{t}", func(w http.ResponseWriter, r *http.Request) {
		if !auth(w, r) {
			return
		}
		if f.lookup == -1 {
			_, _ = w.Write([]byte(`not json`))
			return
		}
		if f.lookup != 0 {
			http.Error(w, `{}`, f.lookup)
			return
		}
		if r.PathValue("t") != f.existing {
			http.NotFound(w, r)
			return
		}
		_, _ = w.Write([]byte(`{"id":"` + f.existing + `"}`))
	})
	return mux
}

func readyEngineAt(t *testing.T, url string) *Engine {
	t.Helper()
	e := NewEngine(EngineConfig{Root: t.TempDir()})
	e.hs = Handshake{URL: url, Token: "tok", PID: 1}
	e.state = EngineState{Status: EngineReady, URL: url}
	return e
}

func TestLaunchURLUsesFirstProjectTimelineAndFreshCode(t *testing.T) {
	f := &fakeEditorEngine{projects: `{"items":[{"id":"p1"},{"id":"p2"}]}`, timelines: "t9", consumed: map[string]bool{}}
	srv := httptest.NewServer(f.handler())
	defer srv.Close()
	l := NewEditorLauncher(readyEngineAt(t, srv.URL))
	l.Memory = &memTimelines{}
	got, err := l.LaunchURL(t.Context())
	if err != nil {
		t.Fatal(err)
	}
	want := srv.URL + "/app/bootstrap?code=code-1&next=%2Fapp%2Feditor%2Flocal%2F%3Fproject%3Dp1%26timeline%3Dt9"
	if got != want {
		t.Fatalf("got %s want %s", got, want)
	}
}

func TestLaunchURLNamedFailures(t *testing.T) {
	cases := []struct {
		name, projects, timelines, code string
		notReady                        bool
	}{
		{"no project", `[]`, "", CodeNoProject, false},
		{"no timeline", `[{"id":"p1"}]`, "", CodeEngineAnswer, false},
		{"bad answer", `nope`, "", CodeEngineAnswer, false},
		{"not ready", ``, "", CodeEngineNotReady, true},
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			f := &fakeEditorEngine{projects: tc.projects, timelines: tc.timelines, consumed: map[string]bool{}}
			srv := httptest.NewServer(f.handler())
			defer srv.Close()
			e := readyEngineAt(t, srv.URL)
			if tc.notReady {
				e.state = EngineState{Status: FailedStatus(CodeEngineExited)}
			}
			l := NewEditorLauncher(e)
			l.Memory = &memTimelines{}
			_, err := l.LaunchURL(t.Context())
			var ee *EngineError
			if !errors.As(err, &ee) || ee.Code != tc.code {
				t.Fatalf("err %v want %s", err, tc.code)
			}
		})
	}
}

func TestNavigationAllowed(t *testing.T) {
	origin := "http://127.0.0.1:4321"
	for target, want := range map[string]bool{
		"http://127.0.0.1:4321/app/editor/local/?x=1": true,
		"http://127.0.0.1:4322/app/":                  false,
		"https://127.0.0.1:4321/app/":                 false,
		"http://localhost:4321/app/":                  false,
		"http://127.0.0.1:4321@evil.test/":            false,
		"http://evil.test/":                           false,
		"javascript:alert(1)":                         false,
	} {
		if NavigationAllowed(origin, target) != want {
			t.Errorf("%s want %v", target, want)
		}
	}
}

func TestEngineMenuNeverShowsToken(t *testing.T) {
	e := readyEngineAt(t, "http://127.0.0.1:1")
	for _, it := range EngineMenu(e) {
		if strings.Contains(it.Label, "tok") && !strings.Contains(it.Label, "Engine: ready") {
			t.Fatal("token in label")
		}
	}
}

func TestValidEditorLaunchURL(t *testing.T) {
	for raw, want := range map[string]bool{
		"http://127.0.0.1:4321/app/bootstrap?code=a&next=%2Fapp%2F": true,
		"http://[::1]:4321/app/bootstrap?code=a":                    true,
		"http://127.0.0.1:4321/app/other":                           false,
		"http://evil.test:4321/app/bootstrap?code=a":                false,
		"http://127.0.0.1@evil.test:4321/app/bootstrap":             false,
		"file:///etc/passwd":                                        false,
		"":                                                          false,
	} {
		if ValidEditorLaunchURL(raw) != want {
			t.Errorf("%q want %v", raw, want)
		}
	}
}

func TestEngineMenuOpenEditorEnabledPerState(t *testing.T) {
	if runtime.GOOS == "windows" {
		t.Skip("the editor window is unsupported on windows, so the menu has no Open editor item")
	}
	e := NewEngine(EngineConfig{Root: t.TempDir()})
	for status, want := range map[EngineStatus]bool{
		EngineStopped:                      true,
		EngineStarting:                     false,
		EngineReady:                        true,
		FailedStatus(CodeHandshakeTimeout): true,
	} {
		e.state = EngineState{Status: status}
		var open EngineMenuItem
		for _, it := range EngineMenu(e) {
			if it.ID == ActionOpenEditor {
				open = it
			}
		}
		if open.Enabled != want {
			t.Errorf("%s: enabled %v want %v", status, open.Enabled, want)
		}
	}
}

func TestEngineMenuStatusRowShowsReportedCode(t *testing.T) {
	e := readyEngineAt(t, "http://127.0.0.1:1")
	e.Report(CodeNoTimeline)
	rows := EngineMenu(e)
	if got := rows[len(rows)-1].Label; got != "Engine: ready (no_timeline)" {
		t.Fatalf("row %q", got)
	}
}

func TestOpenStartsStoppedEngineThenSpawns(t *testing.T) {
	if runtime.GOOS == "windows" {
		t.Skip("Open refuses on windows with editor_window_unsupported")
	}
	f := &fakeEditorEngine{projects: `[{"id":"p1"}]`, timelines: "t1", consumed: map[string]bool{}}
	srv := httptest.NewServer(f.handler())
	defer srv.Close()
	cfg := fakeEngineConfig(t, "handshake-env")
	cfg.Env = append(cfg.Env, "REELBOLT_TEST_ENGINE_URL="+srv.URL)
	e := NewEngine(cfg)
	defer e.Stop()
	var spawned string
	l := NewEditorLauncher(e)
	l.Memory = &memTimelines{}
	if err := l.Open(t.Context(), func(u string) error { spawned = u; return nil }); err != nil {
		t.Fatal(err)
	}
	if e.State().Status != EngineReady || !strings.HasPrefix(spawned, srv.URL+"/app/bootstrap?code=") {
		t.Fatalf("state %v spawned %q", e.State().Status, spawned)
	}
}

func TestOpenRetriesAfterFailureAndReportsCode(t *testing.T) {
	if runtime.GOOS == "windows" {
		t.Skip("Open refuses on windows with editor_window_unsupported")
	}
	cfg := fakeEngineConfig(t, "exit")
	e := NewEngine(cfg)
	l := NewEditorLauncher(e)
	l.Memory = &memTimelines{}
	err := l.Open(t.Context(), func(string) error { return nil })
	if ErrorCode(err) != CodeEngineExited || e.StatusLine() != "failed:engine_exited (engine_exited)" && !strings.Contains(e.StatusLine(), CodeEngineExited) {
		t.Fatalf("err %v line %q", err, e.StatusLine())
	}
	if err := l.Open(t.Context(), func(string) error { return nil }); ErrorCode(err) != CodeEngineExited {
		t.Fatalf("second attempt did not retry: %v", err)
	}
}

func TestOpenDoesNotDoubleStart(t *testing.T) {
	if runtime.GOOS == "windows" {
		t.Skip("Open refuses on windows with editor_window_unsupported")
	}
	cfg := fakeEngineConfig(t, "silent")
	cfg.HandshakeTimeout = 400 * time.Millisecond
	e := NewEngine(cfg)
	l := NewEditorLauncher(e)
	l.Memory = &memTimelines{}
	first := make(chan error, 1)
	go func() { first <- l.Open(t.Context(), func(string) error { return nil }) }()
	deadline := time.Now().Add(2 * time.Second)
	for e.State().Status != EngineStarting && time.Now().Before(deadline) {
		time.Sleep(5 * time.Millisecond)
	}
	if err := l.Open(t.Context(), func(string) error { t.Fatal("spawned"); return nil }); err != nil {
		t.Fatal(err)
	}
	if ErrorCode(<-first) != CodeHandshakeTimeout {
		t.Fatal("first open did not time out")
	}
}

func TestDescribeErrorMapsEveryCode(t *testing.T) {
	for code := range errorMessages {
		c, msg := DescribeError(engineErr(code, "x"))
		if c != code || msg == "" || strings.Contains(msg, code) {
			t.Errorf("%s -> %q %q", code, c, msg)
		}
	}
	if c, m := DescribeError(http.ErrAbortHandler); c != "unknown_error" || m == "" {
		t.Fatal("unknown error not mapped")
	}
}

func TestNavGuardReturnsHomeAfterTheFirstLoad(t *testing.T) {
	g, ok := NewNavGuard("http://127.0.0.1:4321/app/bootstrap?code=c&next=%2Fapp%2Feditor%2Flocal%2F%3Fproject%3Dp%26timeline%3Dt")
	if !ok {
		t.Fatal("guard refused a valid launch url")
	}
	if g.HomeURL() != "http://127.0.0.1:4321/app/editor/local/?project=p&timeline=t" {
		t.Fatalf("home %s", g.HomeURL())
	}
	steps := []GuardAction{GuardAllow, GuardGoHome, GuardAllow, GuardGoHome, GuardAllow}
	for i, want := range steps {
		if got := g.OnLoadStarted(); got != want {
			t.Fatalf("load %d: %v want %v", i+1, got, want)
		}
	}
	if _, ok := NewNavGuard("http://evil.test/app/bootstrap?code=c"); ok {
		t.Fatal("guard built for a foreign url")
	}
}

type memTimelines struct{ m map[string]string }

func (m *memTimelines) Get(p string) string { return m.m[p] }
func (m *memTimelines) Set(p, t string) {
	if m.m == nil {
		m.m = map[string]string{}
	}
	m.m[p] = t
}

func TestTimelineIsRememberedAndRecreatedWhenGone(t *testing.T) {
	f := &fakeEditorEngine{projects: `[{"id":"p1"}]`, timelines: "new1", existing: "old", consumed: map[string]bool{}}
	srv := httptest.NewServer(f.handler())
	defer srv.Close()
	l := NewEditorLauncher(readyEngineAt(t, srv.URL))
	l.Memory = &memTimelines{m: map[string]string{"p1": "old"}}
	if got, err := l.firstTimeline(t.Context(), srv.URL, "tok", "p1"); err != nil || got != "old" {
		t.Fatalf("remembered: %q %v", got, err)
	}
	f.existing = ""
	if got, err := l.firstTimeline(t.Context(), srv.URL, "tok", "p1"); err != nil || got != "new1" {
		t.Fatalf("recreate: %q %v", got, err)
	}
	if l.Memory.Get("p1") != "new1" {
		t.Fatal("new timeline not remembered")
	}
}

func TestRememberedTimelineLookupFailuresCreateNothing(t *testing.T) {
	for name, status := range map[string]int{"server error": 500, "unauthorized": 401, "malformed": -1} {
		t.Run(name, func(t *testing.T) {
			f := &fakeEditorEngine{projects: `[{"id":"p1"}]`, timelines: "new1", existing: "old", lookup: status, consumed: map[string]bool{}}
			srv := httptest.NewServer(f.handler())
			defer srv.Close()
			l := NewEditorLauncher(readyEngineAt(t, srv.URL))
			l.Memory = &memTimelines{m: map[string]string{"p1": "old"}}
			_, err := l.firstTimeline(t.Context(), srv.URL, "tok", "p1")
			if ErrorCode(err) != CodeEngineAnswer {
				t.Fatalf("err %v", err)
			}
			if f.creates != 0 || l.Memory.Get("p1") != "old" {
				t.Fatalf("creates %d memory %q", f.creates, l.Memory.Get("p1"))
			}
		})
	}
}

func TestRememberedTimelineLookupNetworkFailureCreatesNothing(t *testing.T) {
	f := &fakeEditorEngine{projects: `[{"id":"p1"}]`, timelines: "new1", consumed: map[string]bool{}}
	srv := httptest.NewServer(f.handler())
	url := srv.URL
	srv.Close()
	l := NewEditorLauncher(readyEngineAt(t, url))
	l.Memory = &memTimelines{m: map[string]string{"p1": "old"}}
	_, err := l.firstTimeline(t.Context(), url, "tok", "p1")
	if ErrorCode(err) != CodeEngineAnswer || f.creates != 0 || l.Memory.Get("p1") != "old" {
		t.Fatalf("err %v creates %d", err, f.creates)
	}
}

func TestOpenReportsLauncherErrorOnReadyEngine(t *testing.T) {
	if runtime.GOOS == "windows" {
		t.Skip("Open refuses on windows with editor_window_unsupported")
	}
	f := &fakeEditorEngine{projects: `[]`, consumed: map[string]bool{}}
	srv := httptest.NewServer(f.handler())
	defer srv.Close()
	e := readyEngineAt(t, srv.URL)
	l := NewEditorLauncher(e)
	l.Memory = &memTimelines{}
	err := l.Open(t.Context(), func(string) error { t.Fatal("spawned"); return nil })
	if ErrorCode(err) != CodeNoProject {
		t.Fatalf("err %v", err)
	}
	rows := EngineMenu(e)
	if got := rows[len(rows)-1].Label; got != "Engine: ready ("+CodeNoProject+")" {
		t.Fatalf("tray row %q", got)
	}
	if code, msg := DescribeError(err); code != CodeNoProject || msg == "" || msg == errorMessages[CodeEngineAnswer] {
		t.Fatalf("dialog %q %q", code, msg)
	}
}

func TestEditorWindowIsOfferedWhereAHostExists(t *testing.T) {
	e := readyEngineAt(t, "http://127.0.0.1:1")
	has := func(rows []EngineMenuItem) bool {
		for _, r := range rows {
			if r.ID == ActionOpenEditor {
				return true
			}
		}
		return false
	}
	for _, goos := range []string{"linux", "darwin"} {
		if !has(EngineMenuFor(e, goos)) {
			t.Fatalf("%s menu has no Open editor", goos)
		}
	}
	rows := EngineMenuFor(e, "windows")
	if has(rows) || len(rows) != 2 || rows[0].ID != ActionOpenEngineFolder {
		t.Fatalf("windows menu without a host %+v", rows)
	}
	e.cfg.WindowsEditorHost = true
	if !has(EngineMenuFor(e, "windows")) {
		t.Fatal("windows menu with a host has no Open editor")
	}
}

func TestEditorWindowRefusalNamesItsCode(t *testing.T) {
	if EditorWindowRefusal("linux", false) != nil || EditorWindowRefusal("darwin", false) != nil {
		t.Fatal("linux or darwin refused")
	}
	if EditorWindowRefusal("windows", true) != nil {
		t.Fatal("windows with a host refused")
	}
	err := EditorWindowRefusal("windows", false)
	if ErrorCode(err) != CodeEditorWindowOS {
		t.Fatalf("err %v", err)
	}
	if _, msg := DescribeError(err); msg == "" || msg == errorMessages[CodeEngineAnswer] {
		t.Fatalf("message %q", msg)
	}
}
