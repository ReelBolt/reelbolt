package cmd

import (
	"bytes"
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"strings"
	"sync/atomic"
	"testing"

	"github.com/ReelBolt/reelbolt/cli/internal/exitcode"
)

type result struct {
	code   int
	stdout string
	stderr string
}

func run(env map[string]string, args ...string) result {
	var stdout, stderr bytes.Buffer
	merged := map[string]string{"REELBOLT_NO_KEYRING": "1", "REELBOLT_CONFIG_DIR": filepath.Join(os.TempDir(), "reelbolt-cmd-test-absent")}
	for name, value := range env {
		merged[name] = value
	}
	code := Execute(args, Env{Stdout: &stdout, Stderr: &stderr, Getenv: func(name string) string { return merged[name] }})
	return result{code, stdout.String(), stderr.String()}
}

func TestExitCodesForUsageAndConfiguration(t *testing.T) {
	cases := []struct {
		name string
		args []string
		code int
	}{
		{"unknown flag", []string{"version", "--nope"}, exitcode.Usage},
		{"unknown command", []string{"frobnicate"}, exitcode.Usage},
		{"insecure server", []string{"doctor", "--server", "http://example.com"}, exitcode.Usage},
		{"proxy conflict", []string{"doctor", "--proxy", "http://p:1", "--no-proxy"}, exitcode.Usage},
		{"version", []string{"version"}, exitcode.OK},
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			if got := run(nil, tc.args...); got.code != tc.code {
				t.Fatalf("exit %d, want %d (stderr %q)", got.code, tc.code, got.stderr)
			}
		})
	}
}

func TestHTTPSRefusalNamesTheCode(t *testing.T) {
	got := run(nil, "doctor", "--json", "--server", "http://example.com")
	if got.code != exitcode.Usage || !strings.Contains(got.stderr, "server_insecure") {
		t.Fatalf("exit %d stderr %q", got.code, got.stderr)
	}
	var envelope struct {
		OK    bool `json:"ok"`
		Error struct {
			Code string `json:"code"`
		} `json:"error"`
	}
	if err := json.Unmarshal([]byte(got.stdout), &envelope); err != nil || envelope.OK || envelope.Error.Code != "server_insecure" {
		t.Fatalf("stdout %q err %v", got.stdout, err)
	}
}

func TestVersionOutputs(t *testing.T) {
	if got := run(nil, "version"); got.stdout != "dev\n" {
		t.Fatalf("stdout %q", got.stdout)
	}
	if got := run(nil, "--version"); got.stdout != "reelbolt dev\n" {
		t.Fatalf("stdout %q", got.stdout)
	}
	got := run(nil, "version", "--json")
	if got.stdout != `{"ok":true,"operation":"version","result":{"version":"dev"}}`+"\n" {
		t.Fatalf("stdout %q", got.stdout)
	}
}

func TestDryRunRedactsAndSendsNothing(t *testing.T) {
	var hits atomic.Int32
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) { hits.Add(1) }))
	defer server.Close()
	got := run(map[string]string{"REELBOLT_API_KEY": "rbk_topsecret"}, "doctor", "--dry-run", "--server", server.URL)
	if got.code != 0 || hits.Load() != 0 {
		t.Fatalf("exit %d hits %d", got.code, hits.Load())
	}
	if strings.Contains(got.stdout+got.stderr, "rbk_topsecret") || !strings.Contains(got.stdout, "[redacted]") {
		t.Fatalf("stdout %q stderr %q", got.stdout, got.stderr)
	}
	if !strings.Contains(got.stdout, "/api/public/v1/openapi.json") {
		t.Fatalf("stdout %q", got.stdout)
	}
}

func doctorServer(status int, body string) *httptest.Server {
	return httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.URL.Path != "/api/public/v1/openapi.json" {
			http.NotFound(w, r)
			return
		}
		w.WriteHeader(status)
		w.Write([]byte(body))
	}))
}

func TestDoctorJSONShape(t *testing.T) {
	server := doctorServer(200, `{"info":{"version":"1.4.0"}}`)
	defer server.Close()
	got := run(nil, "doctor", "--json", "--no-proxy", "--server", server.URL)
	if got.code != 0 {
		t.Fatalf("exit %d stderr %q", got.code, got.stderr)
	}
	var envelope struct {
		OK        bool           `json:"ok"`
		Operation string         `json:"operation"`
		Result    map[string]any `json:"result"`
	}
	if err := json.Unmarshal([]byte(got.stdout), &envelope); err != nil {
		t.Fatalf("stdout %q: %v", got.stdout, err)
	}
	if !envelope.OK || envelope.Operation != "doctor" {
		t.Fatalf("envelope %+v", envelope)
	}
	for _, key := range []string{"compatible", "version", "path", "server", "openapiVersion", "scopes", "proxy", "signedIn", "reachable"} {
		if _, present := envelope.Result[key]; !present {
			t.Fatalf("missing %q in %v", key, envelope.Result)
		}
	}
	if envelope.Result["compatible"] != false || envelope.Result["openapiVersion"] != "1.4.0" || envelope.Result["reachable"] != true {
		t.Fatalf("result %v", envelope.Result)
	}
	if scopes, ok := envelope.Result["scopes"].([]any); !ok || len(scopes) != 0 {
		t.Fatalf("scopes %v", envelope.Result["scopes"])
	}
}

func TestDoctorTreats401AsReachableAndUnreachableAsNetworkExit(t *testing.T) {
	unauthorised := doctorServer(401, `{"error":{"code":"unauthorized","message":"sign in"}}`)
	defer unauthorised.Close()
	got := run(nil, "doctor", "--no-proxy", "--server", unauthorised.URL)
	if got.code != 0 || !strings.Contains(got.stdout, "reachable: true") {
		t.Fatalf("exit %d stdout %q", got.code, got.stdout)
	}
	dead := httptest.NewServer(http.NotFoundHandler())
	address := dead.URL
	dead.Close()
	got = run(nil, "doctor", "--json", "--no-proxy", "--server", address)
	if got.code != exitcode.Network || strings.Count(got.stdout, "\n") != 1 || !strings.Contains(got.stdout, `"reachable":false`) {
		t.Fatalf("exit %d stdout %q", got.code, got.stdout)
	}
}

func TestDoctorMapsRefusalToExitFour(t *testing.T) {
	server := doctorServer(404, `{"error":{"code":"not_found","message":"gone"}}`)
	defer server.Close()
	got := run(nil, "doctor", "--no-proxy", "--server", server.URL)
	if got.code != exitcode.Refused || !strings.Contains(got.stderr, "not_found") {
		t.Fatalf("exit %d stderr %q", got.code, got.stderr)
	}
}

func TestAPIKeyIsNeverEchoed(t *testing.T) {
	server := doctorServer(200, `{}`)
	defer server.Close()
	got := run(map[string]string{"REELBOLT_API_KEY": "rbk_topsecret"}, "doctor", "--json", "--verbose", "--no-proxy", "--server", server.URL)
	if strings.Contains(got.stdout+got.stderr, "rbk_topsecret") {
		t.Fatalf("key leaked: %q %q", got.stdout, got.stderr)
	}
}
