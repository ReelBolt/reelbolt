package cmd

import (
	"bytes"
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"runtime"
	"strings"
	"sync"
	"testing"

	"github.com/ReelBolt/reelbolt/cli/internal/config"
	"github.com/ReelBolt/reelbolt/cli/internal/engine"
	"github.com/ReelBolt/reelbolt/cli/internal/exitcode"
)

const localToken = "engine-token-xyz"

type fakeEngine struct {
	*httptest.Server
	mu      sync.Mutex
	auth    []string
	paths   []string
	root    string
	configs map[string]string
	noMark  bool
	index   []byte
}

func subsetSpec(t *testing.T) []byte {
	t.Helper()
	full, err := os.ReadFile(committedSpec)
	if err != nil {
		t.Fatal(err)
	}
	var document map[string]any
	if err := json.Unmarshal(full, &document); err != nil {
		t.Fatal(err)
	}
	paths := document["paths"].(map[string]any)
	for path := range paths {
		if path != "/api/public/v1/projects" {
			delete(paths, path)
		}
	}
	encoded, _ := json.Marshal(document)
	return encoded
}

func newFakeEngine(t *testing.T) *fakeEngine {
	t.Helper()
	spec := subsetSpec(t)
	fake := &fakeEngine{root: t.TempDir()}
	fake.Server = httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		fake.mu.Lock()
		fake.auth = append(fake.auth, r.Header.Get("Authorization"))
		fake.paths = append(fake.paths, r.URL.Path)
		noMark, index := fake.noMark, fake.index
		fake.mu.Unlock()
		if !noMark {
			w.Header().Set(engine.IdentityHeader, engine.Answer(localToken, r.Header.Get(engine.ChallengeHeader)))
			w.Header().Set(engine.VersionHeader, "0.9.2")
		}
		if r.URL.Path == "/api/public/v1/openapi.json" {
			w.Write(spec)
			return
		}
		if r.URL.Path == "/docs/api/index.json" {
			w.Write(index)
			return
		}
		if r.Header.Get("Authorization") != "Bearer "+localToken {
			w.WriteHeader(http.StatusUnauthorized)
			return
		}
		switch r.URL.Path {
		case "/docs/api/index.json":
			w.Write(index)
		case "/api/public/v1/engine/info":
			w.Write([]byte(`{"version":"0.9.1","ffmpeg":true}`))
		default:
			w.Write([]byte(`{"items":[]}`))
		}
	}))
	t.Cleanup(fake.Close)
	fake.writeHandshake(t, fake.URL, localToken, os.Getpid(), 0o600)
	fake.configs = map[string]string{"XDG_CONFIG_HOME": t.TempDir(), "REELBOLT_API_KEY": "rbk_must_not_be_used"}
	for _, args := range [][]string{
		{"target", "add", "laptop", "--kind", "local", "--root", fake.root, "--engine", "/nonexistent/engine"},
		{"target", "add", "cloud", "--kind", "hosted", "--server", "https://cloud.example"},
	} {
		if got := run(fake.configs, args...); got.code != 0 {
			t.Fatalf("%v: %s", args, got.stderr)
		}
	}
	return fake
}

func (f *fakeEngine) writeHandshake(t *testing.T, url, token string, pid int, mode os.FileMode) {
	t.Helper()
	os.MkdirAll(engine.StateDir(f.root), 0o700)
	encoded, _ := json.Marshal(engine.Handshake{URL: url, Token: token, PID: pid})
	if err := os.WriteFile(engine.HandshakePath(f.root), encoded, mode); err != nil {
		t.Fatal(err)
	}
	os.Chmod(engine.HandshakePath(f.root), mode)
}

func (f *fakeEngine) run(extra map[string]string, args ...string) result {
	env := map[string]string{}
	for key, value := range f.configs {
		env[key] = value
	}
	for key, value := range extra {
		env[key] = value
	}
	return runTuned(env, func(options engine.Options) engine.Options {
		options.LookPath = func(string) (string, error) { return "", os.ErrNotExist }
		options.Bundled = func() []string { return nil }
		return options
	}, args...)
}

func runTuned(env map[string]string, tune func(engine.Options) engine.Options, args ...string) result {
	var stdout, stderr bytes.Buffer
	merged := map[string]string{"REELBOLT_NO_KEYRING": "1", "REELBOLT_CONFIG_DIR": filepath.Join(os.TempDir(), "reelbolt-cmd-test-absent")}
	for name, value := range env {
		merged[name] = value
	}
	code := Execute(args, Env{Stdout: &stdout, Stderr: &stderr, Getenv: func(name string) string { return merged[name] }, EngineTune: tune})
	return result{code, stdout.String(), stderr.String()}
}

func TestLocalServedVerbUsesTheEngineTokenOnly(t *testing.T) {
	fake := newFakeEngine(t)
	got := fake.run(map[string]string{"HTTPS_PROXY": "http://127.0.0.1:1", "HTTP_PROXY": "http://127.0.0.1:1"}, "--target", "laptop", "--server", "https://evil.example", "projects", "list")
	if got.code != exitcode.OK {
		t.Fatalf("exit %d %s", got.code, got.stderr)
	}
	fake.mu.Lock()
	defer fake.mu.Unlock()
	for index, header := range fake.auth {
		if header != "Bearer "+localToken && fake.paths[index] != "/api/public/v1/openapi.json" {
			t.Fatalf("bearer %q", header)
		}
	}
	if len(fake.paths) < 2 || strings.Contains(strings.Join(fake.auth, ""), "rbk_must_not_be_used") {
		t.Fatalf("paths %v", fake.paths)
	}
}

func TestLocalUnservedVerbIsNotAvailableLocally(t *testing.T) {
	fake := newFakeEngine(t)
	got := fake.run(nil, "--target", "laptop", "templates", "list")
	if got.code != exitcode.Unavailable || !strings.Contains(got.stderr, "NOT_AVAILABLE_LOCALLY") || !strings.Contains(got.stderr, "templates.list") || !strings.Contains(got.stderr, "--target cloud") {
		t.Fatalf("exit %d %s", got.code, got.stderr)
	}
	schema := fake.run(nil, "--target", "laptop", "schema", "templates.list")
	if schema.code != exitcode.Unavailable {
		t.Fatalf("schema exit %d %s", schema.code, schema.stderr)
	}
	if bogus := fake.run(nil, "--target", "laptop", "schema", "no.such"); bogus.code != exitcode.Usage {
		t.Fatalf("bogus exit %d", bogus.code)
	}
}

func TestLocalApiListShowsOnlyServedOperations(t *testing.T) {
	fake := newFakeEngine(t)
	got := fake.run(nil, "--target", "laptop", "api", "list")
	if got.code != 0 || !strings.Contains(got.stdout, "projects.list") || strings.Contains(got.stdout, "templates.list") {
		t.Fatalf("exit %d out %.200s err %s", got.code, got.stdout, got.stderr)
	}
}

func TestLocalHandshakeProblemsAreRefusedBeforeAnyRequest(t *testing.T) {
	fake := newFakeEngine(t)
	fake.writeHandshake(t, "http://example.com:9", localToken, os.Getpid(), 0o600)
	if got := fake.run(nil, "--target", "laptop", "projects", "list"); got.code != exitcode.Unavailable || !strings.Contains(got.stderr, "ENGINE_HANDSHAKE_INVALID") || strings.Contains(got.stderr, localToken) {
		t.Fatalf("non loopback: %d %s", got.code, got.stderr)
	}
	if runtime.GOOS != "windows" {
		fake.writeHandshake(t, fake.URL, localToken, os.Getpid(), 0o644)
		if got := fake.run(nil, "--target", "laptop", "projects", "list"); got.code != exitcode.Unavailable || !strings.Contains(got.stderr, "ENGINE_HANDSHAKE_INSECURE") {
			t.Fatalf("insecure: %d %s", got.code, got.stderr)
		}
	}
	fake.mu.Lock()
	defer fake.mu.Unlock()
	if len(fake.paths) != 0 {
		t.Fatalf("requests were sent: %v", fake.paths)
	}
}

func TestLocalStaleHandshakeWithoutEngineBinary(t *testing.T) {
	fake := newFakeEngine(t)
	fake.writeHandshake(t, "http://127.0.0.1:1", localToken, os.Getpid(), 0o600)
	got := fake.run(nil, "--target", "laptop", "projects", "list")
	if got.code != exitcode.Unavailable || !strings.Contains(got.stderr, "ENGINE_NOT_FOUND") {
		t.Fatalf("%d %s", got.code, got.stderr)
	}
}

func TestEngineCommands(t *testing.T) {
	fake := newFakeEngine(t)
	status := fake.run(nil, "--target", "laptop", "--json", "engine", "status")
	if status.code != 0 || !strings.Contains(status.stdout, `"running":true`) || strings.Contains(status.stdout, localToken) {
		t.Fatalf("status %d %s", status.code, status.stdout)
	}
	hosted := fake.run(nil, "--target", "cloud", "engine", "status")
	if hosted.code != exitcode.Usage || !strings.Contains(hosted.stderr, "engine_commands_local_only") {
		t.Fatalf("hosted %d %s", hosted.code, hosted.stderr)
	}
	none := runTuned(map[string]string{"XDG_CONFIG_HOME": t.TempDir()}, nil, "engine", "status")
	if none.code != exitcode.Usage || !strings.Contains(none.stderr, "engine_commands_local_only") {
		t.Fatalf("no target %d %s", none.code, none.stderr)
	}
	if err := os.WriteFile(engine.LogPath(fake.root), []byte("one\ntwo\n{\"token\":\"x\"}\nthree\n"), 0o600); err != nil {
		t.Fatal(err)
	}
	logs := fake.run(nil, "--target", "laptop", "engine", "logs", "--lines", "3")
	if logs.code != 0 || strings.Contains(logs.stdout, "token") || !strings.Contains(logs.stdout, "three") || strings.Contains(logs.stdout, "one") {
		t.Fatalf("logs %d %q", logs.code, logs.stdout)
	}
}

func TestLocalDoctorReportsEngineInfo(t *testing.T) {
	fake := newFakeEngine(t)
	got := fake.run(nil, "--target", "laptop", "--json", "doctor")
	if got.code != 0 || !strings.Contains(got.stdout, `"engine":{"running":true`) || !strings.Contains(got.stdout, `"version":"0.9.2","ffmpeg":true`) || !strings.Contains(got.stdout, `"target":{"name":"laptop","kind":"local"}`) {
		t.Fatalf("%d %s", got.code, got.stdout)
	}
	if strings.Contains(got.stdout, localToken) {
		t.Fatal("token printed")
	}
}

func TestLocalEngineWithoutTheIdentityMarkerGetsNoToken(t *testing.T) {
	fake := newFakeEngine(t)
	fake.noMark = true
	for _, args := range [][]string{{"projects", "list"}, {"doctor"}} {
		got := fake.run(nil, append([]string{"--target", "laptop"}, args...)...)
		if got.code != exitcode.Unavailable || !strings.Contains(got.stderr, "ENGINE_IDENTITY_UNCONFIRMED") {
			t.Fatalf("%v: %d %s", args, got.code, got.stderr)
		}
	}
	fake.mu.Lock()
	defer fake.mu.Unlock()
	for _, header := range fake.auth {
		if header != "" {
			t.Fatalf("a credential was sent: %q", header)
		}
	}
}

func TestLocalTargetIgnoresTheProxyFlag(t *testing.T) {
	fake := newFakeEngine(t)
	got := fake.run(nil, "--target", "laptop", "--proxy", "http://127.0.0.1:1", "projects", "list")
	if got.code != exitcode.OK {
		t.Fatalf("%d %s", got.code, got.stderr)
	}
}

func TestLocalSearchFiltersToServedOperationsBeforeTheLimit(t *testing.T) {
	fake := newFakeEngine(t)
	var operations []string
	for i := 0; i < maxOperationHits+3; i++ {
		operations = append(operations, `{"name":"gone`+strings.Repeat("x", i)+`.list","command":"c","summary":"list list list","method":"GET","path":"/api/public/v1/gone","scopes":[],"docs":""}`)
	}
	operations = append(operations, `{"name":"projects.list","command":"c","summary":"list","method":"GET","path":"/api/public/v1/projects","scopes":[],"docs":""}`)
	fake.index = []byte(`{"version":1,"generatedFrom":"sha256:x","operations":[` + strings.Join(operations, ",") + `],"pages":[]}`)
	got := fake.run(nil, "--target", "laptop", "--json", "search", "list")
	if got.code != 0 || !strings.Contains(got.stdout, `"name":"projects.list"`) || strings.Contains(got.stdout, "gone") {
		t.Fatalf("%d %s", got.code, got.stdout)
	}
}

func TestAuthCommandsNeverUseTheEnvKeyOnALocalTarget(t *testing.T) {
	fake := newFakeEngine(t)
	cases := []struct {
		args []string
		code int
	}{
		{[]string{"auth", "status"}, exitcode.OK},
		{[]string{"auth", "login", "--api-key"}, exitcode.Usage},
		{[]string{"auth", "login"}, exitcode.Usage},
		{[]string{"auth", "logout"}, exitcode.Usage},
		{[]string{"doctor"}, exitcode.OK},
		{[]string{"projects", "list"}, exitcode.OK},
	}
	for _, tc := range cases {
		t.Run(strings.Join(tc.args, " "), func(t *testing.T) {
			got := fake.run(map[string]string{"REELBOLT_API_KEY": "rbk_must_not_be_used"}, append([]string{"--target", "laptop"}, tc.args...)...)
			if got.code != tc.code {
				t.Fatalf("exit %d want %d: %s %s", got.code, tc.code, got.stdout, got.stderr)
			}
			if tc.code == exitcode.Usage && !strings.Contains(got.stderr, "auth_not_applicable_locally") {
				t.Fatalf("stderr %s", got.stderr)
			}
			if strings.Contains(got.stdout+got.stderr, "rbk_must_not_be_used") {
				t.Fatal("the env key surfaced in the output")
			}
		})
	}
	fake.mu.Lock()
	defer fake.mu.Unlock()
	for _, header := range fake.auth {
		if strings.Contains(header, "rbk_") {
			t.Fatalf("the engine saw %q", header)
		}
	}
}

func TestLocalSessionRefusesEvenWhenReachedDirectly(t *testing.T) {
	instance := &app{env: Env{Getenv: func(string) string { return "" }}}
	cfg := config.Config{Target: config.TargetInfo{Name: "x", Kind: "local"}}
	if _, err := instance.session(cfg); exitcode.CodeOf(err) != "auth_not_applicable_locally" {
		t.Fatalf("err %v", err)
	}
}
