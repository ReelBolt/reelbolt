package ui

import (
	"io"
	"net/http"
	"net/http/cookiejar"
	"net/url"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

func TestRealEngineEditorLaunch(t *testing.T) {
	enginePath, uiDir := os.Getenv(EnginePathEnv), os.Getenv(EditorUIDirEnv)
	if enginePath == "" || uiDir == "" {
		t.Skip("set REELBOLT_ENGINE_PATH and REELBOLT_EDITOR_UI_DIR to run the real-engine check")
	}
	root := t.TempDir()
	if err := os.MkdirAll(filepath.Join(root, "demo"), 0o755); err != nil {
		t.Fatal(err)
	}
	cfg := EngineConfig{EnginePath: enginePath, UIDir: uiDir, Root: root, HandshakeTimeout: 60 * time.Second}

	first := NewEngine(cfg)
	if err := first.Start(t.Context()); err != nil {
		t.Fatalf("start: %v", err)
	}
	defer first.Stop()
	if first.State().Reused {
		t.Fatal("a fresh root reused an engine")
	}

	second := NewEngine(cfg)
	if err := second.Start(t.Context()); err != nil {
		t.Fatalf("reuse: %v", err)
	}
	if st := second.State(); !st.Reused || st.URL != first.State().URL {
		t.Fatalf("second engine did not reuse the first: %+v", st)
	}

	launcher := NewEditorLauncher(second)
	launcher.Memory = &memTimelines{}
	launch, err := launcher.LaunchURL(t.Context())
	if err != nil {
		t.Fatalf("launch url: %v", err)
	}
	u, _ := url.Parse(launch)
	next := u.Query().Get("next")
	if u.Path != "/app/bootstrap" || len(u.Query().Get("code")) != 43 || !strings.HasPrefix(next, "/app/editor/local/?project=") {
		t.Fatalf("unexpected launch url shape: path=%s next=%s", u.Path, next)
	}

	jar, _ := cookiejar.New(nil)
	client := &http.Client{Jar: jar, Timeout: 20 * time.Second, CheckRedirect: func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse }}
	get := func(target string) *http.Response {
		req, err := http.NewRequestWithContext(t.Context(), http.MethodGet, target, nil)
		if err != nil {
			t.Fatal(err)
		}
		resp, err := client.Do(req)
		if err != nil {
			t.Fatal(err)
		}
		return resp
	}

	resp := get(launch)
	resp.Body.Close()
	if resp.StatusCode != http.StatusFound || resp.Header.Get("Location") != next {
		t.Fatalf("bootstrap: %d Location=%s want %s", resp.StatusCode, resp.Header.Get("Location"), next)
	}
	if resp.Header.Get("Cache-Control") != "no-store" || resp.Header.Get("Referrer-Policy") != "no-referrer" {
		t.Fatalf("bootstrap headers: %v", resp.Header)
	}
	cookies := resp.Cookies()
	token, _ := second.Token()
	if len(cookies) != 1 || cookies[0].Name != CookieName || !cookies[0].HttpOnly || cookies[0].SameSite != http.SameSiteStrictMode ||
		cookies[0].Path != "/" || cookies[0].Domain != "" || cookies[0].Value != UICookieValue(token) {
		t.Fatalf("cookie attributes: %+v", cookies)
	}

	again := get(launch)
	again.Body.Close()
	if again.StatusCode != http.StatusUnauthorized {
		t.Fatalf("code reuse: %d", again.StatusCode)
	}

	page := get(second.Origin() + next)
	body, _ := io.ReadAll(io.LimitReader(page.Body, 2048))
	page.Body.Close()
	if page.StatusCode != http.StatusOK || !strings.Contains(string(body), "<html") {
		t.Fatalf("editor page: %d", page.StatusCode)
	}
	capabilities := get(second.Origin() + "/api/v1/local/capabilities")
	capabilities.Body.Close()
	if capabilities.StatusCode != http.StatusOK {
		t.Fatalf("capabilities: %d", capabilities.StatusCode)
	}
}
