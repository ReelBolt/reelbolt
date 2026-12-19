package ui

import (
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"log"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"strings"
	"testing"

	"github.com/ReelBolt/reelbolt/runner/internal/config"
)

var testSecret = strings.Repeat("x", 16) + "1234"

type memKeys struct {
	key     string
	host    string
	readErr error
	setErr  error
}

func (m *memKeys) Key(host string) (string, error) {
	if m.readErr != nil {
		return "", m.readErr
	}
	if m.host != host {
		return "", nil
	}
	return m.key, nil
}

func (m *memKeys) SetKey(k, host string) error {
	if m.setErr != nil {
		return m.setErr
	}
	m.key, m.host = k, host
	return nil
}

func (m *memKeys) DeleteKey() error { m.key, m.host = "", ""; return nil }

func (m *memKeys) Settings() (config.Transcription, error) {
	c, err := config.Load()
	if err != nil {
		return config.Transcription{}, err
	}
	return c.Transcription, nil
}
func (m *memKeys) Save(t config.Transcription) error {
	c, err := config.Load()
	if err != nil {
		return err
	}
	if err := c.SetTranscription(t); err != nil {
		return err
	}
	return c.Save()
}

func aiKeysApp(t *testing.T) (*App, *memKeys) {
	t.Helper()
	t.Setenv("XDG_CONFIG_HOME", t.TempDir())
	t.Setenv("HOME", t.TempDir())
	mem := &memKeys{}
	return &App{opts: AppOptions{AIKeys: mem}}, mem
}

func TestSaveAIKeysRejectsPlainHTTPOnARemoteHost(t *testing.T) {
	app, _ := aiKeysApp(t)
	res := app.SaveAIKeys(AIKeysPatch{Endpoint: "http://api.example.com/v1", APIKey: testSecret})
	if res.OK || !strings.Contains(res.Message, "https") {
		t.Fatalf("got %+v", res)
	}
	if res := app.SaveAIKeys(AIKeysPatch{Endpoint: "http://127.0.0.1:9000/v1"}); !res.OK {
		t.Fatalf("loopback http refused: %+v", res)
	}
}

func TestAIKeyNeverLeavesTheCredentialStore(t *testing.T) {
	app, mem := aiKeysApp(t)
	var logs bytes.Buffer
	app.opts.Logger = log.New(&logs, "", 0)

	res := app.SaveAIKeys(AIKeysPatch{Endpoint: "https://api.example.com/v1", Model: "whisper-1", APIKey: testSecret})
	if !res.OK {
		t.Fatalf("save: %+v", res)
	}
	if mem.key != testSecret {
		t.Fatal("the key did not reach the credential store")
	}

	dir, err := config.Dir()
	if err != nil {
		t.Fatal(err)
	}
	walkErr := filepath.Walk(dir, func(p string, info os.FileInfo, err error) error {
		if err == nil && !info.IsDir() {
			b, _ := os.ReadFile(p)
			if strings.Contains(string(b), testSecret) {
				t.Errorf("the key is in %s", p)
			}
		}
		return nil
	})
	if walkErr != nil {
		t.Fatal(walkErr)
	}

	srv := httptest.NewServer(Handler(app))
	defer srv.Close()
	for _, call := range []struct{ method, path, body string }{
		{"GET", "/ai-keys", ""},
		{"POST", "/ai-keys", `{"endpoint":"https://api.example.com/v1","apiKey":"` + testSecret + `"}`},
		{"POST", "/ai-keys", `{bad json ` + testSecret},
		{"POST", "/ai-keys/test", ""},
		{"DELETE", "/ai-keys", ""},
	} {
		req, _ := http.NewRequestWithContext(t.Context(), call.method, srv.URL+call.path, strings.NewReader(call.body))
		resp, err := http.DefaultClient.Do(req)
		if err != nil {
			t.Fatal(err)
		}
		var buf bytes.Buffer
		if _, err := buf.ReadFrom(resp.Body); err != nil {
			t.Fatal(err)
		}
		resp.Body.Close()
		if strings.Contains(buf.String(), testSecret) {
			t.Errorf("%s %s echoed the key: %s", call.method, call.path, buf.String())
		}
	}
	if strings.Contains(logs.String(), testSecret) {
		t.Error("the key is in the log")
	}
}

func TestAIKeysDocShowsOnlySavedAndLastFour(t *testing.T) {
	app, _ := aiKeysApp(t)
	app.SaveAIKeys(AIKeysPatch{Endpoint: "https://api.example.com/v1", APIKey: testSecret})
	doc := app.AIKeys()
	b, _ := json.Marshal(doc)
	if !doc.KeySaved || doc.KeyHint != "...1234" || strings.Contains(string(b), testSecret) {
		t.Fatalf("doc = %s", b)
	}
}

func TestRemoveAIKey(t *testing.T) {
	app, mem := aiKeysApp(t)
	app.SaveAIKeys(AIKeysPatch{Endpoint: "https://api.example.com/v1", APIKey: testSecret})
	if res := app.RemoveAIKey(); !res.OK || mem.key != "" || res.Doc.KeySaved {
		t.Fatalf("got %+v key=%q", res, mem.key)
	}
}

func TestSaveWithoutKeyKeepsTheStoredKey(t *testing.T) {
	app, mem := aiKeysApp(t)
	app.SaveAIKeys(AIKeysPatch{Endpoint: "https://api.example.com/v1", APIKey: testSecret})
	app.SaveAIKeys(AIKeysPatch{Endpoint: "https://api.example.com/v2", Model: "x"})
	if mem.key != testSecret {
		t.Fatal("the stored key was lost")
	}
}

func TestTestAIKeysSendsAnAuthenticatedGetToModels(t *testing.T) {
	var gotAuth, gotPath, gotMethod string
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		gotAuth, gotPath, gotMethod = r.Header.Get("Authorization"), r.URL.Path, r.Method
		if gotAuth != "Bearer "+testSecret {
			w.WriteHeader(http.StatusUnauthorized)
		}
	}))
	defer srv.Close()
	app, _ := aiKeysApp(t)
	if res := app.SaveAIKeys(AIKeysPatch{Endpoint: srv.URL + "/v1", APIKey: testSecret}); !res.OK {
		t.Fatalf("save: %+v", res)
	}
	res := app.TestAIKeys(context.Background())
	if !res.OK || gotMethod != "GET" || gotPath != "/v1/models" || gotAuth != "Bearer "+testSecret {
		t.Fatalf("res=%+v method=%s path=%s", res, gotMethod, gotPath)
	}
	app.SaveAIKeys(AIKeysPatch{Endpoint: srv.URL + "/v1", APIKey: strings.Repeat("y", 20)})
	res = app.TestAIKeys(context.Background())
	if res.OK || !strings.Contains(res.Message, "rejected") {
		t.Fatalf("res=%+v", res)
	}
}

func TestTranscriptionEnvOnlyWhenConfigured(t *testing.T) {
	set := config.Transcription{Endpoint: "https://api.example.com/v1"}
	key := ""
	env := func() TranscriptionLaunch {
		return transcriptionEnv(
			func() (config.Transcription, error) { return set, nil },
			func(string) (string, error) { return key, nil })
	}
	if l := env(); l.Env != nil || l.Key != "" {
		t.Fatal("env without a key")
	}
	key = testSecret
	got := env()
	want := []string{
		"REELBOLT_TRANSCRIPTION_ENDPOINT=https://api.example.com/v1",
		"REELBOLT_TRANSCRIPTION_MODEL=whisper-1",
		"REELBOLT_TRANSCRIPTION_KEY_STDIN=1",
	}
	if strings.Join(got.Env, "|") != strings.Join(want, "|") || got.Key != testSecret {
		t.Fatalf("got %+v", got)
	}
	for _, kv := range got.Env {
		if strings.Contains(kv, testSecret) {
			t.Fatal("the key is in the environment")
		}
	}
	set.Endpoint = ""
	if l := env(); l.Env != nil || l.Key != "" {
		t.Fatal("env without an endpoint")
	}
}

func TestEndpointValidationParity(t *testing.T) {
	cases := map[string]bool{
		"https://api.openai.com/v1":        true,
		"https://127.0.0.1:8443/v1":        true,
		"http://localhost:9000/v1":         true,
		"http://127.5.5.5/v1":              true,
		"http://[::1]:9000/v1":             true,
		"http://api.example.com/v1":        false,
		"http://10.0.0.5/v1":               false,
		"https://10.0.0.5/v1":              false,
		"https://192.168.1.2/v1":           false,
		"https://169.254.169.254/v1":       false,
		"https://[fe80::1]/v1":             false,
		"https://100.64.1.1/v1":            false,
		"https://100.101.102.103/v1":       false,
		"https://0.1.2.3/v1":               false,
		"https://[fec0::1]/v1":             false,
		"https://[fd00::1]/v1":             false,
		"https://api.example.com:99999/v1": false,
		"https://api.example.com:8443/v1":  true,
		"https://100.128.0.1/v1":           true,
		"https://[::ffff:10.0.0.1]/v1":     false,
		"https://[::ffff:8.8.8.8]/v1":      false,
		"https://[::ffff:127.0.0.1]/v1":    false,
		"http://[::ffff:127.0.0.1]/v1":     false,
		"https://[64:ff9b::a00:1]/v1":      false,
		"https://[2002:a00:1::]/v1":        false,
		"https://[::10.0.0.1]/v1":          false,
		"http://foo.localhost/v1":          false,
		"ftp://api.example.com":            false,
		"https://user:pw@api.example.com":  false,
	}
	for raw, ok := range cases {
		_, err := config.ParseTranscriptionEndpoint(raw)
		if (err == nil) != ok {
			t.Errorf("%s: err=%v want ok=%v", raw, err, ok)
		}
	}
	if err := (config.Transcription{Model: strings.Repeat("a", 129)}).Validate(); err == nil {
		t.Error("long model accepted")
	}
	if err := (config.Transcription{Model: "whis\x00per"}).Validate(); err == nil {
		t.Error("control character accepted")
	}
}

func TestChangingTheHostDropsTheStoredKey(t *testing.T) {
	app, mem := aiKeysApp(t)
	app.SaveAIKeys(AIKeysPatch{Endpoint: "https://api.example.com/v1", APIKey: testSecret})
	res := app.SaveAIKeys(AIKeysPatch{Endpoint: "https://other.example.org/v1"})
	if !res.OK || mem.key != "" || res.Doc.KeySaved {
		t.Fatalf("res=%+v key=%q", res, mem.key)
	}
	if !strings.Contains(res.Message, "Paste the key again") {
		t.Fatalf("message %q", res.Message)
	}
	app.SaveAIKeys(AIKeysPatch{Endpoint: "https://api.example.com/v1", APIKey: testSecret})
	res = app.SaveAIKeys(AIKeysPatch{Endpoint: "https://api.example.com/v2"})
	if mem.key != testSecret || !res.Doc.KeySaved {
		t.Fatal("same host lost the key")
	}
}

func TestAKeyBoundToAnotherHostIsNotUsed(t *testing.T) {
	app, mem := aiKeysApp(t)
	app.SaveAIKeys(AIKeysPatch{Endpoint: "https://api.example.com/v1", APIKey: testSecret})
	mem.host = "elsewhere.example.org"
	if res := app.TestAIKeys(context.Background()); res.OK || !strings.Contains(res.Message, "API key") {
		t.Fatalf("res=%+v", res)
	}
}

func TestUnreadableKeyIsSurfacedNotSkipped(t *testing.T) {
	app, mem := aiKeysApp(t)
	app.SaveAIKeys(AIKeysPatch{Endpoint: "https://api.example.com/v1", APIKey: testSecret})
	mem.readErr = errors.New("locked")
	if doc := app.AIKeys(); doc.KeyError == "" || doc.KeySaved {
		t.Fatalf("doc=%+v", doc)
	}
	if res := app.TestAIKeys(context.Background()); res.OK || !strings.Contains(res.Message, "credential store") {
		t.Fatalf("res=%+v", res)
	}
	l := transcriptionEnv(mem.Settings, mem.Key)
	if l.Key != "" || len(l.Env) != 1 || l.Env[0] != "REELBOLT_TRANSCRIPTION_KEY_UNAVAILABLE=1" {
		t.Fatalf("launch = %+v", l)
	}
}

func TestFailedKeyStoreRollsTheSettingsBack(t *testing.T) {
	app, mem := aiKeysApp(t)
	app.SaveAIKeys(AIKeysPatch{Endpoint: "https://api.example.com/v1", Model: "old"})
	mem.setErr = errors.New("denied")
	res := app.SaveAIKeys(AIKeysPatch{Endpoint: "https://new.example.com/v1", Model: "new", APIKey: testSecret})
	if res.OK || res.Doc.Endpoint != "https://api.example.com/v1" || res.Doc.Model != "old" {
		t.Fatalf("res=%+v", res)
	}
}

func TestAIKeysHandlersRoundTrip(t *testing.T) {
	app, _ := aiKeysApp(t)
	srv := httptest.NewServer(Handler(app))
	defer srv.Close()
	do := func(method, path, body string) AIKeysResult {
		req, _ := http.NewRequestWithContext(t.Context(), method, srv.URL+path, strings.NewReader(body))
		resp, err := http.DefaultClient.Do(req)
		if err != nil {
			t.Fatal(err)
		}
		defer resp.Body.Close()
		var r AIKeysResult
		if method == "GET" {
			if err := json.NewDecoder(resp.Body).Decode(&r.Doc); err != nil {
				t.Fatal(err)
			}
			return r
		}
		if err := json.NewDecoder(resp.Body).Decode(&r); err != nil {
			t.Fatal(err)
		}
		return r
	}
	if r := do("POST", "/ai-keys", `{"endpoint":"http://api.example.com","apiKey":"`+testSecret+`"}`); r.OK {
		t.Fatalf("insecure endpoint accepted: %+v", r)
	}
	if r := do("POST", "/ai-keys", `{"endpoint":"https://api.example.com/v1","apiKey":"`+testSecret+`"}`); !r.OK || !r.Doc.KeySaved {
		t.Fatalf("save: %+v", r)
	}
	if r := do("GET", "/ai-keys", ""); r.Doc.KeyHint != "...1234" {
		t.Fatalf("get: %+v", r.Doc)
	}
	if r := do("DELETE", "/ai-keys", ""); !r.OK || r.Doc.KeySaved {
		t.Fatalf("delete: %+v", r)
	}
	if r := do("POST", "/ai-keys/test", ""); r.OK {
		t.Fatalf("test without a key passed: %+v", r)
	}
}

func TestDialRefusesInternalAddresses(t *testing.T) {
	for _, addr := range []string{"10.0.0.5:443", "100.64.1.1:443", "169.254.169.254:80", "[fec0::1]:443", "[fd00::1]:443", "0.1.2.3:80"} {
		if err := refuseInternalDial(false)("tcp", addr, nil); err == nil {
			t.Errorf("%s was dialled", addr)
		}
	}
	if err := refuseInternalDial(false)("tcp", "127.0.0.1:8080", nil); err == nil {
		t.Error("loopback allowed for a hostname")
	}
	for _, addr := range []string{"[64:ff9b::a00:1]:443", "[2002:a00:1::]:443", "[::10.0.0.1]:443"} {
		if err := refuseInternalDial(false)("tcp", addr, nil); err == nil {
			t.Errorf("%s was dialled", addr)
		}
	}
	for _, addr := range []string{"127.0.0.1:8080", "[::1]:8080", "93.184.216.34:443"} {
		if err := refuseInternalDial(true)("tcp", addr, nil); err != nil {
			t.Errorf("%s refused: %v", addr, err)
		}
	}
}

func TestTestActionDoesNotFollowRedirects(t *testing.T) {
	hit := false
	target := httptest.NewServer(http.HandlerFunc(func(http.ResponseWriter, *http.Request) { hit = true }))
	defer target.Close()
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		http.Redirect(w, r, target.URL, http.StatusFound)
	}))
	defer srv.Close()
	app, _ := aiKeysApp(t)
	app.SaveAIKeys(AIKeysPatch{Endpoint: srv.URL + "/v1", APIKey: testSecret})
	if res := app.TestAIKeys(context.Background()); res.OK || hit {
		t.Fatalf("res=%+v redirected=%v", res, hit)
	}
}
