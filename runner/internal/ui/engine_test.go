package ui

import (
	"bufio"
	"crypto/hmac"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"github.com/ReelBolt/reelbolt/runner/internal/config"
	"net/http"
	"net/http/httptest"
	"net/url"
	"os"
	"path/filepath"
	"runtime"
	"strings"
	"testing"
	"time"
)

const helperModeEnv = "REELBOLT_TEST_ENGINE_MODE"

func TestMain(m *testing.M) {
	switch os.Getenv(helperModeEnv) {
	case "":
		os.Exit(m.Run())
	case "ready":
		fmt.Printf("{\"url\":\"http://127.0.0.1:4321\",\"token\":\"tok\",\"pid\":%d}\n", os.Getpid())
		time.Sleep(time.Minute)
	case "badjson":
		fmt.Println("not json")
		time.Sleep(time.Minute)
	case "silent":
		time.Sleep(time.Minute)
	case "handshake-env":
		fmt.Printf("{\"url\":%q,\"token\":\"tok\",\"pid\":%d}\n", os.Getenv("REELBOLT_TEST_ENGINE_URL"), os.Getpid())
		time.Sleep(time.Minute)
	case "close-stdout":
		os.Stdout.Close()
		time.Sleep(time.Minute)
	case "exit":
		os.Exit(3)
	case "env":
		line := ""
		if os.Getenv("REELBOLT_TRANSCRIPTION_KEY_STDIN") == "1" {
			line, _ = bufio.NewReader(os.Stdin).ReadString('\n')
		}
		fmt.Printf("{\"url\":\"http://127.0.0.1:1\",\"token\":%q,\"pid\":1}\n", strings.Join([]string{
			os.Getenv("REELBOLT_TRANSCRIPTION_ENDPOINT"), os.Getenv("REELBOLT_TRANSCRIPTION_MODEL"),
			os.Getenv("REELBOLT_TRANSCRIPTION_API_KEY"), strings.TrimSpace(line), os.Getenv("REELBOLT_TRANSCRIPTION_KEY_UNAVAILABLE"),
		}, "|"))
		time.Sleep(time.Minute)
	case "aiconfig":
		line := ""
		if os.Getenv("REELBOLT_AI_CONFIG_STDIN") == "1" {
			line, _ = bufio.NewReader(os.Stdin).ReadString('\n')
		}
		leak := "no"
		for _, kv := range os.Environ() {
			if strings.Contains(kv, "sk-") || strings.Contains(kv, "brk-") {
				leak = "yes"
			}
		}
		fmt.Printf("{\"url\":\"http://127.0.0.1:1\",\"token\":%q,\"pid\":1}\n", leak+"|"+strings.TrimSpace(line))
		time.Sleep(time.Minute)
	case "args":
		fmt.Printf("{\"url\":\"http://127.0.0.1:1\",\"token\":%q,\"pid\":1}\n", strings.Join(os.Args[1:], " "))
		time.Sleep(time.Minute)
	}
	os.Exit(0)
}

func fakeEngineConfig(t *testing.T, mode string) EngineConfig {
	t.Helper()
	dir := t.TempDir()
	index := filepath.Join(dir, "editor", "local", "index.html")
	if err := os.MkdirAll(filepath.Dir(index), 0o755); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(index, []byte("<html>"), 0o600); err != nil {
		t.Fatal(err)
	}
	return EngineConfig{
		EnginePath:       os.Args[0],
		UIDir:            dir,
		Root:             t.TempDir(),
		HandshakeTimeout: 3 * time.Second,
		Env:              []string{helperModeEnv + "=" + mode},
	}
}

func TestEngineReady(t *testing.T) {
	e := NewEngine(fakeEngineConfig(t, "ready"))
	if err := e.Start(t.Context()); err != nil {
		t.Fatal(err)
	}
	defer e.Stop()
	st := e.State()
	if st.Status != EngineReady || st.URL != "http://127.0.0.1:4321" {
		t.Fatalf("state %+v", st)
	}
	if c, ok := e.UICookie(); !ok || c != UICookieValue("tok") {
		t.Fatal("cookie")
	}
	if strings.Contains(e.StatusLine(), "tok") {
		t.Fatal("status leaks token")
	}
	e.Stop()
	if e.State().Status != EngineStopped {
		t.Fatalf("after stop %v", e.State().Status)
	}
	if _, ok := e.UICookie(); ok {
		t.Fatal("cookie after stop")
	}
}

func TestEngineArgs(t *testing.T) {
	cfg := fakeEngineConfig(t, "args")
	e := NewEngine(cfg)
	if err := e.Start(t.Context()); err != nil {
		t.Fatal(err)
	}
	defer e.Stop()
	tok, _ := e.Token()
	want := "serve --root " + cfg.Root + " --ui " + cfg.UIDir + " --port 0"
	if tok != want {
		t.Fatalf("args %q want %q", tok, want)
	}
}

func TestEngineHandshakeTimeout(t *testing.T) {
	cfg := fakeEngineConfig(t, "silent")
	cfg.HandshakeTimeout = 300 * time.Millisecond
	e := NewEngine(cfg)
	err := e.Start(t.Context())
	assertCode(t, e, err, CodeHandshakeTimeout)
}

func TestEngineBadJSON(t *testing.T) {
	e := NewEngine(fakeEngineConfig(t, "badjson"))
	assertCode(t, e, e.Start(t.Context()), CodeHandshakeInvalid)
}

func TestEngineExitsBeforeHandshake(t *testing.T) {
	e := NewEngine(fakeEngineConfig(t, "exit"))
	assertCode(t, e, e.Start(t.Context()), CodeEngineExited)
}

func TestEngineChildExitsAfterReady(t *testing.T) {
	e := NewEngine(fakeEngineConfig(t, "ready"))
	if err := e.Start(t.Context()); err != nil {
		t.Fatal(err)
	}
	e.mu.Lock()
	cmd := e.cmd
	e.mu.Unlock()
	_ = cmd.Process.Kill()
	deadline := time.Now().Add(3 * time.Second)
	for e.State().Status != FailedStatus(CodeEngineExited) && time.Now().Before(deadline) {
		time.Sleep(10 * time.Millisecond)
	}
	if e.State().Status != FailedStatus(CodeEngineExited) {
		t.Fatalf("state %v", e.State().Status)
	}
}

func TestEngineNamedConfigErrors(t *testing.T) {
	cases := []struct {
		name string
		edit func(*EngineConfig)
		code string
	}{
		{"no engine", func(c *EngineConfig) { c.EnginePath = "" }, CodeEnginePathMissing},
		{"engine absent", func(c *EngineConfig) { c.EnginePath = filepath.Join(c.Root, "nope") }, CodeEngineNotFound},
		{"no ui", func(c *EngineConfig) { c.UIDir = "" }, CodeUIDirMissing},
		{"ui absent", func(c *EngineConfig) { c.UIDir = filepath.Join(c.Root, "nope") }, CodeUIDirNotFound},
		{"ui without an index", func(c *EngineConfig) { c.UIDir = c.Root }, CodeUIDirIncomplete},
		{"ui index is a folder", func(c *EngineConfig) {
			if err := os.MkdirAll(filepath.Join(c.Root, "editor", "local", "index.html"), 0o755); err != nil {
				panic(err)
			}
			c.UIDir = c.Root
		}, CodeUIDirIncomplete},
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			cfg := fakeEngineConfig(t, "ready")
			tc.edit(&cfg)
			e := NewEngine(cfg)
			assertCode(t, e, e.Start(t.Context()), tc.code)
		})
	}
}

func assertCode(t *testing.T, e *Engine, err error, code string) {
	t.Helper()
	var ee *EngineError
	if !errors.As(err, &ee) || ee.Code != code {
		t.Fatalf("err %v want %s", err, code)
	}
	if e.State().Status != FailedStatus(code) {
		t.Fatalf("status %v", e.State().Status)
	}
}

func liveEngineServer(t *testing.T, token string) *httptest.Server {
	t.Helper()
	return httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.URL.Path == bootstrapPath {
			http.Error(w, "{}", http.StatusUnauthorized)
			return
		}
		mac := hmac.New(sha256.New, []byte(token))
		mac.Write([]byte(r.Header.Get("X-ReelBolt-Challenge")))
		w.Header().Set("X-ReelBolt-Engine", hex.EncodeToString(mac.Sum(nil)))
		w.WriteHeader(http.StatusOK)
	}))
}

func writeHandshake(t *testing.T, root string, hs Handshake) {
	t.Helper()
	dir := filepath.Join(root, ".reelbolt")
	if err := os.MkdirAll(dir, 0o700); err != nil {
		t.Fatal(err)
	}
	raw, _ := json.Marshal(hs)
	if err := os.WriteFile(filepath.Join(dir, "engine.json"), raw, 0o600); err != nil {
		t.Fatal(err)
	}
}

func TestEngineReusesLiveEngine(t *testing.T) {
	if runtime.GOOS == "windows" {
		t.Skip("trusted handshake reads are unavailable on windows (readTrustedHandshake returns false)")
	}
	srv := liveEngineServer(t, "live")
	defer srv.Close()
	cfg := fakeEngineConfig(t, "exit")
	cfg.EnginePath = ""
	cfg.PIDAlive = func(int) bool { return true }
	cfg.PIDRunsEngine = func(int, string) bool { return true }
	writeHandshake(t, cfg.Root, Handshake{URL: srv.URL, Token: "live", PID: 42})
	e := NewEngine(cfg)
	if err := e.Start(t.Context()); err != nil {
		t.Fatal(err)
	}
	st := e.State()
	if st.Status != EngineReady || !st.Reused || st.URL != srv.URL {
		t.Fatalf("state %+v", st)
	}
	e.Stop()
}

func TestEngineRefusesLiveEngineItCannotHandTheCurrentAIConfiguration(t *testing.T) {
	if runtime.GOOS == "windows" {
		t.Skip("trusted handshake reads are unavailable on windows (readTrustedHandshake returns false)")
	}
	srv := liveEngineServer(t, "live")
	defer srv.Close()
	cfg := fakeEngineConfig(t, "exit")
	cfg.EnginePath = ""
	cfg.PIDAlive = func(int) bool { return true }
	cfg.PIDRunsEngine = func(int, string) bool { return true }
	cfg.EnvFunc = func() TranscriptionLaunch { return TranscriptionLaunch{} }
	writeHandshake(t, cfg.Root, Handshake{URL: srv.URL, Token: "live", PID: 42})
	e := NewEngine(cfg)
	assertCode(t, e, e.Start(t.Context()), CodeEngineStaleConfig)
}

func TestEngineIgnoresStaleHandshake(t *testing.T) {
	srv := liveEngineServer(t, "live")
	defer srv.Close()
	cases := map[string]func(*EngineConfig){
		"dead pid":    func(c *EngineConfig) { c.PIDAlive = func(int) bool { return false } },
		"wrong token": func(c *EngineConfig) { writeHandshake(t, c.Root, Handshake{URL: srv.URL, Token: "other", PID: 42}) },
		"unreachable": func(c *EngineConfig) {
			writeHandshake(t, c.Root, Handshake{URL: "http://127.0.0.1:1", Token: "live", PID: 42})
		},
	}
	for name, edit := range cases {
		t.Run(name, func(t *testing.T) {
			cfg := fakeEngineConfig(t, "ready")
			cfg.PIDAlive = func(int) bool { return true }
			cfg.PIDRunsEngine = func(int, string) bool { return true }
			writeHandshake(t, cfg.Root, Handshake{URL: srv.URL, Token: "live", PID: 42})
			edit(&cfg)
			e := NewEngine(cfg)
			if err := e.Start(t.Context()); err != nil {
				t.Fatal(err)
			}
			defer e.Stop()
			if st := e.State(); st.Reused || st.URL != "http://127.0.0.1:4321" {
				t.Fatalf("state %+v", st)
			}
		})
	}
}

func TestEngineRefusesUntrustedHandshake(t *testing.T) {
	srv := liveEngineServer(t, "live")
	defer srv.Close()
	hostile := map[string]func(t *testing.T, c *EngineConfig){
		"non loopback host": func(t *testing.T, c *EngineConfig) {
			writeHandshake(t, c.Root, Handshake{URL: "http://192.0.2.7:9000", Token: "live", PID: 42})
		},
		"hostname not ip": func(t *testing.T, c *EngineConfig) {
			writeHandshake(t, c.Root, Handshake{URL: "http://localhost.evil.test:9000", Token: "live", PID: 42})
		},
		"userinfo trick": func(t *testing.T, c *EngineConfig) {
			writeHandshake(t, c.Root, Handshake{URL: "http://127.0.0.1@evil.test:9000", Token: "live", PID: 42})
		},
		"loose mode": func(t *testing.T, c *EngineConfig) {
			if err := os.Chmod(filepath.Join(c.Root, ".reelbolt", "engine.json"), 0o644); err != nil {
				t.Fatal(err)
			}
		},
		"symlink": func(t *testing.T, c *EngineConfig) {
			p := filepath.Join(c.Root, ".reelbolt", "engine.json")
			real := filepath.Join(t.TempDir(), "real.json")
			if err := os.Rename(p, real); err != nil {
				t.Fatal(err)
			}
			if err := os.Symlink(real, p); err != nil {
				t.Fatal(err)
			}
		},
		"pid not the engine": func(t *testing.T, c *EngineConfig) {
			c.PIDRunsEngine = func(int, string) bool { return false }
		},
		"engine proof wrong": func(t *testing.T, c *EngineConfig) {
			writeHandshake(t, c.Root, Handshake{URL: srv.URL, Token: "forged", PID: 42})
		},
	}
	for name, edit := range hostile {
		t.Run(name, func(t *testing.T) {
			cfg := fakeEngineConfig(t, "ready")
			cfg.PIDAlive = func(int) bool { return true }
			cfg.PIDRunsEngine = func(int, string) bool { return true }
			writeHandshake(t, cfg.Root, Handshake{URL: srv.URL, Token: "live", PID: 42})
			edit(t, &cfg)
			e := NewEngine(cfg)
			if err := e.Start(t.Context()); err != nil {
				t.Fatal(err)
			}
			defer e.Stop()
			if st := e.State(); st.Reused || st.URL != "http://127.0.0.1:4321" {
				t.Fatalf("reused an untrusted engine: %+v", st)
			}
		})
	}
}

func TestLoopbackURL(t *testing.T) {
	for raw, want := range map[string]bool{
		"http://127.0.0.1:80": true, "http://[::1]:80": true, "http://127.0.0.1": false,
		"https://127.0.0.1:80": false, "http://127.0.0.2:80": false, "http://localhost:80": false,
	} {
		if loopbackURL(raw) != want {
			t.Errorf("%s want %v", raw, want)
		}
	}
}

func TestUICookieKnownAnswer(t *testing.T) {
	if got := UICookieValue("abc"); got != "XdUzpFoOP9FWZDRwFPp8lcUa9WvJmPsizMblBHjDnZc" {
		t.Fatalf("cookie %q", got)
	}
}

func TestEngineStopAfterExitBeforeHandshakeReturnsAtOnce(t *testing.T) {
	prev := stopGrace
	stopGrace = 5 * time.Second
	defer func() { stopGrace = prev }()
	e := NewEngine(fakeEngineConfig(t, "exit"))
	assertCode(t, e, e.Start(t.Context()), CodeEngineExited)
	began := time.Now()
	e.Stop()
	if took := time.Since(began); took > time.Second {
		t.Fatalf("Stop took %v after the engine had already exited", took)
	}
}

func TestEngineStdoutClosedWithoutLine(t *testing.T) {
	prev := stopGrace
	stopGrace = 300 * time.Millisecond
	defer func() { stopGrace = prev }()
	e := NewEngine(fakeEngineConfig(t, "close-stdout"))
	assertCode(t, e, e.Start(t.Context()), CodeEngineNoHandshake)
}

func TestEngineRefusesLiveEngineStartedWithoutUI(t *testing.T) {
	if runtime.GOOS == "windows" {
		t.Skip("trusted handshake reads are unavailable on windows (readTrustedHandshake returns false)")
	}
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.URL.Path == bootstrapPath {
			http.NotFound(w, r)
			return
		}
		mac := hmac.New(sha256.New, []byte("live"))
		mac.Write([]byte(r.Header.Get("X-ReelBolt-Challenge")))
		w.Header().Set("X-ReelBolt-Engine", hex.EncodeToString(mac.Sum(nil)))
	}))
	defer srv.Close()
	cfg := fakeEngineConfig(t, "exit")
	cfg.PIDAlive = func(int) bool { return true }
	cfg.PIDRunsEngine = func(int, string) bool { return true }
	writeHandshake(t, cfg.Root, Handshake{URL: srv.URL, Token: "live", PID: 42})
	e := NewEngine(cfg)
	assertCode(t, e, e.Start(t.Context()), CodeEngineWithoutUI)
}

func TestEngineRefusesLocalhostNameEvenWhenItAnswers(t *testing.T) {
	srv := liveEngineServer(t, "live")
	defer srv.Close()
	u, _ := url.Parse(srv.URL)
	cfg := fakeEngineConfig(t, "ready")
	cfg.PIDAlive = func(int) bool { return true }
	cfg.PIDRunsEngine = func(int, string) bool { return true }
	writeHandshake(t, cfg.Root, Handshake{URL: "http://localhost:" + u.Port(), Token: "live", PID: 42})
	e := NewEngine(cfg)
	if err := e.Start(t.Context()); err != nil {
		t.Fatal(err)
	}
	defer e.Stop()
	if e.State().Reused {
		t.Fatal("reused an engine named by hostname")
	}
}

func TestUICookieValue(t *testing.T) {
	mac := hmac.New(sha256.New, []byte("abc"))
	mac.Write([]byte("ui-cookie"))
	if got := UICookieValue("abc"); len(got) != 43 || strings.ContainsAny(got, "=+/") {
		t.Fatalf("shape %q", got)
	}
}

func TestEngineConfigFindsTheEngineAndUINextToTheExecutable(t *testing.T) {
	cases := []struct {
		goos   string
		engine string
	}{{"windows", "reelbolt-engine.exe"}, {"linux", "reelbolt-engine"}}
	for _, c := range cases {
		t.Run(c.goos, func(t *testing.T) {
			// Given a runner folder holding the engine and the editor UI
			dir := t.TempDir()
			if err := os.WriteFile(filepath.Join(dir, c.engine), []byte("x"), 0o755); err != nil {
				t.Fatal(err)
			}
			if err := os.Mkdir(filepath.Join(dir, "editor-ui"), 0o755); err != nil {
				t.Fatal(err)
			}
			// When no environment variable is set
			cfg := engineConfigFrom("root", filepath.Join(dir, "reelbolt-runner-desktop"), c.goos, func(string) string { return "" })
			// Then both are found beside the executable
			if cfg.EnginePath != filepath.Join(dir, c.engine) || cfg.UIDir != filepath.Join(dir, "editor-ui") {
				t.Fatalf("got %q %q", cfg.EnginePath, cfg.UIDir)
			}
		})
	}
}

func TestEngineConfigEnvBeatsTheFolderAndMissingStaysEmpty(t *testing.T) {
	dir := t.TempDir()
	env := map[string]string{EnginePathEnv: "/custom/engine"}
	cfg := engineConfigFrom("root", filepath.Join(dir, "x"), "windows", func(k string) string { return env[k] })
	if cfg.EnginePath != "/custom/engine" || cfg.UIDir != "" {
		t.Fatalf("got %q %q", cfg.EnginePath, cfg.UIDir)
	}
}

func TestEnginePassesTheKeyOnStdinNotInTheEnvironment(t *testing.T) {
	cfg := fakeEngineConfig(t, "env")
	cfg.EnvFunc = func() TranscriptionLaunch {
		return TranscriptionLaunch{
			Env: []string{
				"REELBOLT_TRANSCRIPTION_ENDPOINT=https://api.example.com/v1",
				"REELBOLT_TRANSCRIPTION_MODEL=whisper-1",
				"REELBOLT_TRANSCRIPTION_KEY_STDIN=1",
			},
			Key: "k-1",
		}
	}
	e := NewEngine(cfg)
	if err := e.Start(t.Context()); err != nil {
		t.Fatal(err)
	}
	defer e.Stop()
	if tok, _ := e.Token(); tok != "https://api.example.com/v1|whisper-1||k-1|" {
		t.Fatalf("child saw %q", tok)
	}
}

func TestEngineStripsInheritedTranscriptionEnvWhenUnconfigured(t *testing.T) {
	t.Setenv("REELBOLT_TRANSCRIPTION_API_KEY", "inherited")
	t.Setenv("REELBOLT_TRANSCRIPTION_ENDPOINT", "https://inherited.example.com")
	t.Setenv("REELBOLT_TRANSCRIPTION_KEY_UNAVAILABLE", "1")
	cfg := fakeEngineConfig(t, "env")
	cfg.EnvFunc = func() TranscriptionLaunch { return TranscriptionLaunch{} }
	e := NewEngine(cfg)
	if err := e.Start(t.Context()); err != nil {
		t.Fatal(err)
	}
	defer e.Stop()
	if tok, _ := e.Token(); tok != "||||" {
		t.Fatalf("child saw %q", tok)
	}
}

func TestEngineStartsWithoutTheKeyWhenTheStoreCannotBeRead(t *testing.T) {
	cfg := fakeEngineConfig(t, "env")
	cfg.EnvFunc = func() TranscriptionLaunch {
		return transcriptionEnv(
			func() (config.Transcription, error) {
				return config.Transcription{Endpoint: "https://api.example.com/v1"}, nil
			},
			func(string) (string, error) { return "", errors.New("locked") })
	}
	e := NewEngine(cfg)
	if err := e.Start(t.Context()); err != nil {
		t.Fatal(err)
	}
	defer e.Stop()
	if tok, _ := e.Token(); tok != "||||1" {
		t.Fatalf("child saw %q", tok)
	}
}
