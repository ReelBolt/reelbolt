package cmd

import (
	"bytes"
	"context"
	"encoding/json"
	"io"
	"net/http"
	"net/http/httptest"
	"net/url"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"testing"
	"time"

	"github.com/ReelBolt/reelbolt/cli/internal/config"
	"github.com/ReelBolt/reelbolt/cli/internal/exitcode"
	"github.com/ReelBolt/reelbolt/cli/internal/httpx"
	"github.com/ReelBolt/reelbolt/cli/internal/verbs"
)

const committedSpec = "../../../docs/public-api/openapi-v1.json"

type seen struct {
	method, path, rawQuery, body string
	header                       http.Header
}

type verbServer struct {
	*httptest.Server
	mu       sync.Mutex
	spec     []byte
	requests []seen
	respond  func(r *http.Request, body []byte) (int, string)
}

func newVerbServer(t *testing.T) *verbServer {
	t.Helper()
	spec, err := os.ReadFile(committedSpec)
	if err != nil {
		t.Fatal(err)
	}
	server := &verbServer{spec: spec}
	server.respond = func(*http.Request, []byte) (int, string) { return 200, `{"items":[]}` }
	server.Server = httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		server.mu.Lock()
		defer server.mu.Unlock()
		if r.URL.Path == "/api/public/v1/openapi.json" {
			w.Write(server.spec)
			return
		}
		body, _ := io.ReadAll(r.Body)
		server.requests = append(server.requests, seen{r.Method, r.URL.EscapedPath(), r.URL.RawQuery, string(body), r.Header.Clone()})
		status, reply := server.respond(r, body)
		w.WriteHeader(status)
		io.WriteString(w, reply)
	}))
	t.Cleanup(server.Close)
	return server
}

func (s *verbServer) env() map[string]string {
	return map[string]string{"REELBOLT_URL": s.URL, "REELBOLT_API_KEY": "rbk_secretvalue"}
}

func (s *verbServer) last(t *testing.T) seen {
	t.Helper()
	s.mu.Lock()
	defer s.mu.Unlock()
	if len(s.requests) == 0 {
		t.Fatal("no request reached the server")
	}
	return s.requests[len(s.requests)-1]
}

func TestVerbsBuildTheRequestFromTheirFlags(t *testing.T) {
	cases := []struct {
		args   []string
		method string
		path   string
		query  string
		body   string
	}{
		{[]string{"me", "get"}, "GET", "/api/public/v1/me", "", ""},
		{[]string{"projects", "list", "--limit", "5", "--cursor", "c1"}, "GET", "/api/public/v1/projects", "cursor=c1&limit=5", ""},
		{[]string{"projects", "get", "--project", "p1"}, "GET", "/api/public/v1/projects/p1", "", ""},
		{[]string{"projects", "get", "--project-id", "p2"}, "GET", "/api/public/v1/projects/p2", "", ""},
		{[]string{"projects", "create", "--body", `{"name":"x"}`}, "POST", "/api/public/v1/projects", "", `{"name":"x"}`},
		{[]string{"templates", "list"}, "GET", "/api/public/v1/templates", "", ""},
		{[]string{"files", "list", "--project", "p", "--path-prefix", "a/b", "--mime-prefix", "video"}, "GET", "/api/public/v1/projects/p/files", "mimePrefix=video&pathPrefix=a%2Fb", ""},
		{[]string{"files", "get", "--project", "p", "--file-id", "f"}, "GET", "/api/public/v1/projects/p/files/f", "", ""},
		{[]string{"files", "delete", "--project", "p", "--file-id", "f"}, "DELETE", "/api/public/v1/projects/p/files/f", "", ""},
		{[]string{"files", "import", "--project", "p", "--body", `{"url":"https://e.test/a.mp4"}`}, "POST", "/api/public/v1/projects/p/files/import", "", `{"url":"https://e.test/a.mp4"}`},
		{[]string{"runs", "list", "--project", "p", "--status", "running", "--workflow", "w"}, "GET", "/api/public/v1/projects/p/runs", "status=running&workflowId=w", ""},
		{[]string{"runs", "get", "--project", "p", "--run", "r"}, "GET", "/api/public/v1/projects/p/runs/r", "", ""},
		{[]string{"runs", "stop", "--project", "p", "--run", "r"}, "POST", "/api/public/v1/projects/p/runs/r/stop", "", ""},
		{[]string{"timelines", "get", "--project", "p", "--timeline", "t"}, "GET", "/api/public/v1/projects/p/timelines/t", "", ""},
		{[]string{"timelines", "renders-get", "--project", "p", "--timeline", "t", "--execution", "e"}, "GET", "/api/public/v1/projects/p/timelines/t/renders/e", "", ""},
		{[]string{"webhooks", "get", "--id", "w"}, "GET", "/api/public/v1/webhooks/w", "", ""},
		{[]string{"webhooks", "rotate-secret", "--id", "w", "--revoke-previous"}, "POST", "/api/public/v1/webhooks/w/rotate-secret", "revokePrevious=true", ""},
		{[]string{"outputs", "link", "--project", "p", "--step-result", "s"}, "POST", "/api/public/v1/projects/p/outputs/s/link", "", ""},
		{[]string{"workflows", "list", "--project", "p"}, "GET", "/api/public/v1/projects/p/workflows", "", ""},
	}
	for _, tc := range cases {
		t.Run(strings.Join(tc.args, " "), func(t *testing.T) {
			server := newVerbServer(t)
			got := run(server.env(), tc.args...)
			if got.code != 0 {
				t.Fatalf("exit %d stderr %q", got.code, got.stderr)
			}
			request := server.last(t)
			if request.method != tc.method || request.path != tc.path || request.rawQuery != tc.query || request.body != tc.body {
				t.Fatalf("sent %s %s ?%s %q", request.method, request.path, request.rawQuery, request.body)
			}
			if tc.method != "GET" && request.header.Get("Idempotency-Key") == "" {
				t.Fatal("a mutation went out without an Idempotency-Key")
			}
		})
	}
}

func TestVerbPathValuesAreEscapedAndRefusedWhenUnsafe(t *testing.T) {
	server := newVerbServer(t)
	if got := run(server.env(), "projects", "get", "--project", "a b%"); got.code != 0 {
		t.Fatalf("exit %d %q", got.code, got.stderr)
	}
	if request := server.last(t); request.path != "/api/public/v1/projects/a%20b%25" {
		t.Fatalf("path %q", request.path)
	}
	server.requests = nil
	got := run(server.env(), "projects", "get", "--project", "../x")
	if got.code != exitcode.Usage || !strings.Contains(got.stderr, "param_invalid") || len(server.requests) != 0 {
		t.Fatalf("exit %d %q sent %d", got.code, got.stderr, len(server.requests))
	}
}

func TestVerbMissingRequiredFlagIsAUsageError(t *testing.T) {
	server := newVerbServer(t)
	got := run(server.env(), "runs", "get", "--project", "p")
	if got.code != exitcode.Usage || !strings.Contains(got.stderr, "missing_flag") || !strings.Contains(got.stderr, "--run") {
		t.Fatalf("exit %d %q", got.code, got.stderr)
	}
}

func TestVerbBodyFromFileAndStdin(t *testing.T) {
	server := newVerbServer(t)
	root := payloadRoot(t)
	if err := os.WriteFile(filepath.Join(root, "body.json"), []byte(`{"url":"https://e.test/b.mp4"}`), 0o600); err != nil {
		t.Fatal(err)
	}
	got := run(server.env(), "files", "import", "--project", "p", "--payload-root", root, "--file", "body.json")
	if got.code != 0 || server.last(t).body != `{"url":"https://e.test/b.mp4"}` {
		t.Fatalf("exit %d %q body %q", got.code, got.stderr, server.last(t).body)
	}
	var stdout, stderr bytes.Buffer
	code := Execute([]string{"files", "import", "--project", "p", "--stdin"}, Env{
		Stdout: &stdout, Stderr: &stderr, Stdin: strings.NewReader(`{"url":"https://e.test/c.mp4"}`),
		Getenv: func(name string) string { return server.env()[name] },
	})
	if code != 0 || server.last(t).body != `{"url":"https://e.test/c.mp4"}` {
		t.Fatalf("stdin exit %d %q", code, stderr.String())
	}
}

func TestVerbPassesConflictAndPaymentThroughWithExitFour(t *testing.T) {
	for _, tc := range []struct {
		status int
		code   string
	}{{409, "stale_revision"}, {402, "insufficient_credits"}} {
		server := newVerbServer(t)
		server.respond = func(*http.Request, []byte) (int, string) {
			return tc.status, `{"error":{"code":"` + tc.code + `","message":"refused"}}`
		}
		got := run(server.env(), "--json", "timelines", "update", "--project", "p", "--timeline", "t", "--body", `{"ops":[]}`)
		if got.code != exitcode.Refused || !strings.Contains(got.stdout, tc.code) {
			t.Fatalf("%d: exit %d out %q err %q", tc.status, got.code, got.stdout, got.stderr)
		}
	}
}

func TestVerbDryRunSendsNothingAndQuietPrintsIDs(t *testing.T) {
	server := newVerbServer(t)
	got := run(server.env(), "--dry-run", "projects", "create", "--body", `{"name":"x"}`)
	if got.code != 0 || len(server.requests) != 0 || strings.Contains(got.stdout, "rbk_secretvalue") || !strings.Contains(got.stdout, "POST") {
		t.Fatalf("exit %d out %q sent %d", got.code, got.stdout, len(server.requests))
	}
	server.respond = func(*http.Request, []byte) (int, string) { return 200, `{"id":"p-9","name":"x"}` }
	quiet := run(server.env(), "--quiet", "projects", "get", "--project", "p-9")
	if quiet.code != 0 || strings.TrimSpace(quiet.stdout) != "p-9" {
		t.Fatalf("quiet out %q", quiet.stdout)
	}
}

func TestVerbHelpNamesSummaryFlagsExampleAndScopes(t *testing.T) {
	server := newVerbServer(t)
	got := run(server.env(), "runs", "get", "--help")
	for _, want := range []string{"--project", "--run", "reelbolt runs get --project <id>", "Required scopes"} {
		if !strings.Contains(got.stdout, want) {
			t.Fatalf("help lacks %q: %q", want, got.stdout)
		}
	}
}

func TestEveryGeneratedVerbAppearsInAPIList(t *testing.T) {
	server := newVerbServer(t)
	got := run(server.env(), "--json", "api", "list")
	if got.code != 0 {
		t.Fatalf("exit %d %q", got.code, got.stderr)
	}
	var envelope struct {
		Result []struct {
			Name string `json:"name"`
		} `json:"result"`
	}
	if err := json.Unmarshal([]byte(got.stdout), &envelope); err != nil {
		t.Fatal(err)
	}
	listed := map[string]bool{}
	for _, entry := range envelope.Result {
		listed[entry.Name] = true
	}
	for _, op := range verbs.Operations {
		if !listed[op.Name] {
			t.Errorf("%s is a verb but not in api list", op.Name)
		}
	}
}

func TestTopLevelCommandNamesAreUnique(t *testing.T) {
	instance := &app{env: Env{Stdout: io.Discard, Stderr: io.Discard}}
	seenNames := map[string]bool{}
	for _, command := range instance.root().Commands() {
		if seenNames[command.Name()] {
			t.Errorf("command %s is registered twice", command.Name())
		}
		seenNames[command.Name()] = true
	}
}

func uploadReply(serverURL string, mode string) string {
	if mode == "multipart" {
		return `{"uploadId":"u1","mode":"multipart","partSizeBytes":4,"parts":[{"partNumber":1,"url":"` + serverURL + `/put/1"},{"partNumber":2,"url":"` + serverURL + `/put/2"}],"headers":{}}`
	}
	return `{"uploadId":"u1","mode":"single","parts":[{"partNumber":1,"url":"` + serverURL + `/put/1"}],"headers":{"Content-Type":"video/mp4","x-amz-meta":"k"}}`
}

func TestUploadRunsBeginPutCompleteAndTheStoragePutCarriesNoAuthorization(t *testing.T) {
	server := newVerbServer(t)
	server.respond = func(r *http.Request, body []byte) (int, string) {
		switch {
		case r.Method == "PUT":
			return 200, ""
		case strings.HasSuffix(r.URL.Path, "/files/uploads"):
			return 201, uploadReply(server.URL, "single")
		default:
			return 201, `{"id":"file-1"}`
		}
	}
	root := payloadRoot(t)
	if err := os.WriteFile(filepath.Join(root, "clip.mp4"), []byte("0123456789"), 0o600); err != nil {
		t.Fatal(err)
	}
	got := run(server.env(), "--payload-root", root, "files", "upload", "clip.mp4", "--project", "p")
	if got.code != 0 || !strings.Contains(got.stdout, "file-1") {
		t.Fatalf("exit %d out %q err %q", got.code, got.stdout, got.stderr)
	}
	if !strings.Contains(got.stderr, "uploading clip.mp4") {
		t.Fatalf("no progress on stderr: %q", got.stderr)
	}
	if len(server.requests) != 3 {
		t.Fatalf("%d requests", len(server.requests))
	}
	begin, put, complete := server.requests[0], server.requests[1], server.requests[2]
	if begin.path != "/api/public/v1/projects/p/files/uploads" || !strings.Contains(begin.body, `"sizeBytes":10`) || !strings.Contains(begin.body, `"fileName":"clip.mp4"`) || begin.header.Get("Authorization") == "" {
		t.Fatalf("begin %+v", begin)
	}
	if put.method != "PUT" || put.path != "/put/1" || put.body != "0123456789" || put.header.Get("Authorization") != "" || put.header.Get("X-Amz-Meta") != "k" {
		t.Fatalf("put %+v", put)
	}
	if complete.path != "/api/public/v1/projects/p/files/uploads/u1/complete" || complete.body != "{}" {
		t.Fatalf("complete %+v", complete)
	}
}

func TestUploadMultipartCollectsETags(t *testing.T) {
	server := newVerbServer(t)
	server.respond = func(r *http.Request, body []byte) (int, string) {
		switch {
		case r.Method == "PUT":
			return 200, ""
		case strings.HasSuffix(r.URL.Path, "/files/uploads"):
			return 201, uploadReply(server.URL, "multipart")
		default:
			return 201, `{"id":"file-2"}`
		}
	}
	root := payloadRoot(t)
	if err := os.WriteFile(filepath.Join(root, "a.bin"), []byte("abcdefg"), 0o600); err != nil {
		t.Fatal(err)
	}
	got := run(server.env(), "--payload-root", root, "files", "upload", "a.bin", "--project", "p")
	if got.code != 0 {
		t.Fatalf("exit %d %q", got.code, got.stderr)
	}
	if server.requests[1].body != "abcd" || server.requests[2].body != "efg" {
		t.Fatalf("parts %q %q", server.requests[1].body, server.requests[2].body)
	}
	if !strings.Contains(server.requests[3].body, `"partNumber":2`) {
		t.Fatalf("complete body %q", server.requests[3].body)
	}
}

func TestUploadPassesQuotaRefusalThroughAndRefusesPathsOutsideTheRoot(t *testing.T) {
	server := newVerbServer(t)
	server.respond = func(*http.Request, []byte) (int, string) {
		return 402, `{"error":{"code":"storage_quota_exceeded","message":"quota"}}`
	}
	root := payloadRoot(t)
	if err := os.WriteFile(filepath.Join(root, "a.bin"), []byte("abc"), 0o600); err != nil {
		t.Fatal(err)
	}
	got := run(server.env(), "--payload-root", root, "files", "upload", "a.bin", "--project", "p")
	if got.code != exitcode.Refused || !strings.Contains(got.stderr, "storage_quota_exceeded") || len(server.requests) != 1 {
		t.Fatalf("exit %d %q sent %d", got.code, got.stderr, len(server.requests))
	}
	outside := run(server.env(), "--payload-root", root, "files", "upload", "../x.bin", "--project", "p")
	if outside.code != exitcode.Usage || !strings.Contains(outside.stderr, "PAYLOAD_PATH_OUTSIDE_ROOT") {
		t.Fatalf("exit %d %q", outside.code, outside.stderr)
	}
}

func TestRunsWatchPollsWithBackoffAndExitCodes(t *testing.T) {
	cases := []struct {
		final string
		exit  int
		code  string
	}{{"succeeded", 0, ""}, {"failed", exitcode.Refused, "run_failed"}, {"cancelled", exitcode.Refused, "run_cancelled"}}
	for _, tc := range cases {
		t.Run(tc.final, func(t *testing.T) {
			server := newVerbServer(t)
			statuses := []string{"queued", "running", "running", tc.final}
			polls := 0
			server.respond = func(*http.Request, []byte) (int, string) {
				status := statuses[min(polls, len(statuses)-1)]
				polls++
				return 200, `{"id":"r","status":"` + status + `"}`
			}
			var delays []time.Duration
			var stdout, stderr bytes.Buffer
			code := Execute([]string{"runs", "watch", "r", "--project", "p"}, Env{
				Stdout: &stdout, Stderr: &stderr,
				Getenv: func(name string) string { return server.env()[name] },
				Sleep: func(_ context.Context, delay time.Duration) error {
					delays = append(delays, delay)
					return nil
				},
			})
			if code != tc.exit || !strings.Contains(stdout.String(), tc.final) || (tc.code != "" && !strings.Contains(stderr.String(), tc.code)) {
				t.Fatalf("exit %d out %q err %q", code, stdout.String(), stderr.String())
			}
			if len(delays) != 3 || delays[0] != time.Second || delays[1] != time.Second || delays[2] != 2*time.Second {
				t.Fatalf("delays %v", delays)
			}
			if !strings.Contains(stderr.String(), "run: queued") || !strings.Contains(stderr.String(), "run: "+tc.final) {
				t.Fatalf("stderr %q", stderr.String())
			}
			if request := server.last(t); request.path != "/api/public/v1/projects/p/runs/r" {
				t.Fatalf("path %q", request.path)
			}
		})
	}
}

func TestRendersWatchFollowsTheTimelineRender(t *testing.T) {
	server := newVerbServer(t)
	server.respond = func(*http.Request, []byte) (int, string) { return 200, `{"status":"completed"}` }
	got := run(server.env(), "renders", "watch", "e1", "--project", "p", "--timeline", "t")
	if got.code != 0 || server.last(t).path != "/api/public/v1/projects/p/timelines/t/renders/e1" {
		t.Fatalf("exit %d %q path %q", got.code, got.stderr, server.last(t).path)
	}
}

func TestWatchInterruptStopsWatchingAndNeverTheRun(t *testing.T) {
	server := newVerbServer(t)
	server.respond = func(*http.Request, []byte) (int, string) { return 200, `{"status":"running"}` }
	var stdout, stderr bytes.Buffer
	code := Execute([]string{"runs", "watch", "r", "--project", "p"}, Env{
		Stdout: &stdout, Stderr: &stderr,
		Getenv: func(name string) string { return server.env()[name] },
		Sleep:  func(context.Context, time.Duration) error { return context.Canceled },
	})
	if code != 130 || !strings.Contains(stderr.String(), "watch_interrupted") {
		t.Fatalf("exit %d %q", code, stderr.String())
	}
	for _, request := range server.requests {
		if request.method != "GET" {
			t.Fatalf("watch sent %s %s", request.method, request.path)
		}
	}
}

func doctorSpecServer(t *testing.T, mutate func([]byte) []byte, signedIn bool) *httptest.Server {
	t.Helper()
	spec, err := os.ReadFile(committedSpec)
	if err != nil {
		t.Fatal(err)
	}
	spec = mutate(spec)
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		switch r.URL.Path {
		case "/api/public/v1/openapi.json":
			w.Write(spec)
		case "/api/public/v1/me":
			if !signedIn {
				w.WriteHeader(401)
				io.WriteString(w, `{"error":{"code":"unauthorized","message":"no"}}`)
				return
			}
			io.WriteString(w, `{"scopes":["projects.read"]}`)
		default:
			w.WriteHeader(404)
		}
	}))
	t.Cleanup(server.Close)
	return server
}

func TestDoctorCompatibleWhenSignedInAndSpecAndRequiredOperationsMatch(t *testing.T) {
	server := doctorSpecServer(t, func(b []byte) []byte { return b }, true)
	got := run(map[string]string{"REELBOLT_URL": server.URL, "REELBOLT_API_KEY": "rbk_secretvalue"}, "doctor", "--json")
	if got.code != 0 || !strings.Contains(got.stdout, `"compatible":true`) || strings.Contains(got.stdout, "rbk_secretvalue") {
		t.Fatalf("exit %d out %q err %q", got.code, got.stdout, got.stderr)
	}
}

func TestDoctorNewerUnknownOperationIsStillCompatible(t *testing.T) {
	extra := func(b []byte) []byte {
		var document map[string]any
		json.Unmarshal(b, &document)
		document["info"].(map[string]any)["version"] = "9.9.9"
		document["paths"].(map[string]any)["/api/public/v1/brand-new"] = map[string]any{"get": map[string]any{"summary": "new"}}
		out, _ := json.Marshal(document)
		return out
	}
	server := doctorSpecServer(t, extra, true)
	got := run(map[string]string{"REELBOLT_URL": server.URL, "REELBOLT_API_KEY": "rbk_secretvalue"}, "doctor", "--json")
	if got.code != 0 || !strings.Contains(got.stdout, `"compatible":true`) || !strings.Contains(got.stdout, `"specChanged":true`) {
		t.Fatalf("a newer spec must stay compatible: exit %d %q %q", got.code, got.stdout, got.stderr)
	}
}

func TestDoctorMissingRequiredOperationExitsTwoNamingIt(t *testing.T) {
	drop := func(b []byte) []byte {
		var document map[string]any
		json.Unmarshal(b, &document)
		delete(document["paths"].(map[string]any), "/api/public/v1/projects/{projectId}/runs/{runId}")
		out, _ := json.Marshal(document)
		return out
	}
	server := doctorSpecServer(t, drop, true)
	got := run(map[string]string{"REELBOLT_URL": server.URL, "REELBOLT_API_KEY": "rbk_secretvalue"}, "doctor", "--json")
	if got.code != exitcode.Usage || !strings.Contains(got.stderr, "cli_openapi_outdated") || !strings.Contains(got.stderr, "runs.get") || !strings.Contains(got.stdout, `"compatible":false`) {
		t.Fatalf("exit %d out %q", got.code, got.stdout)
	}
}

func TestDoctorNotSignedInIsNotCompatible(t *testing.T) {
	server := doctorSpecServer(t, func(b []byte) []byte { return b }, false)
	got := run(map[string]string{"REELBOLT_URL": server.URL}, "doctor", "--json")
	if got.code != 0 || !strings.Contains(got.stdout, `"compatible":false`) {
		t.Fatalf("exit %d out %q", got.code, got.stdout)
	}
}

func TestRendersWatchEndsOnPassed(t *testing.T) {
	server := newVerbServer(t)
	server.respond = func(*http.Request, []byte) (int, string) { return 200, `{"status":"Passed"}` }
	got := run(server.env(), "renders", "watch", "e1", "--project", "p", "--timeline", "t")
	if got.code != 0 || !strings.Contains(got.stdout, "Passed") {
		t.Fatalf("exit %d %q %q", got.code, got.stdout, got.stderr)
	}
}

func TestUploadIdempotencyKeyDependsOnTheFileContent(t *testing.T) {
	keys := map[string]bool{}
	root := payloadRoot(t)
	for index, content := range []string{"aaaa", "bbbb", "aaaa"} {
		server := newVerbServer(t)
		server.respond = func(r *http.Request, body []byte) (int, string) {
			switch {
			case r.Method == "PUT":
				return 200, ""
			case strings.HasSuffix(r.URL.Path, "/files/uploads"):
				return 201, uploadReply(server.URL, "single")
			default:
				return 201, `{"id":"f"}`
			}
		}
		name := "f" + string(rune('a'+index)) + ".bin"
		if err := os.WriteFile(filepath.Join(root, name), []byte(content), 0o600); err != nil {
			t.Fatal(err)
		}
		if got := run(server.env(), "--payload-root", root, "files", "upload", name, "--project", "p", "--name", "same.bin"); got.code != 0 {
			t.Fatalf("exit %d %q", got.code, got.stderr)
		}
		keys[content+"|"+server.requests[0].header.Get("Idempotency-Key")] = true
	}
	if len(keys) != 2 {
		t.Fatalf("same-size files must differ and equal files must match: %v", keys)
	}
	distinct := map[string]bool{}
	for key := range keys {
		distinct[strings.SplitN(key, "|", 2)[1]] = true
	}
	if len(distinct) != 2 {
		t.Fatalf("keys %v", keys)
	}
}

func TestStorageTargetsAreValidated(t *testing.T) {
	remote, _ := url.Parse("https://api.example.com")
	session := &apiSession{cfg: config.Config{Server: remote}}
	for _, target := range []string{
		"http://bucket.example.com/x", "https://127.0.0.1/x", "https://169.254.169.254/latest", "https://10.0.0.5/x",
		"https://localhost/x", "https://metadata.google.internal/x", "https://[::1]/x", "ftp://a.example.com/x", "https:///x",
	} {
		if err := session.checkStorageTarget(target); exitcode.CodeOf(err) != "upload_address_refused" {
			t.Errorf("%s was accepted: %v", target, err)
		}
	}
	if err := session.checkStorageTarget("https://bucket.s3.amazonaws.com/x?sig=1"); err != nil {
		t.Errorf("public https refused: %v", err)
	}
	local, _ := url.Parse("http://127.0.0.1:8080")
	dev := &apiSession{cfg: config.Config{Server: local}}
	if err := dev.checkStorageTarget("http://127.0.0.1:9000/x"); err != nil {
		t.Errorf("dev loopback refused: %v", err)
	}
}

func TestPutErrorsCarryNoQueryString(t *testing.T) {
	origin, _ := url.Parse("https://api.example.com")
	client, err := httpx.New(httpx.Options{Server: origin})
	if err != nil {
		t.Fatal(err)
	}
	_, err = client.Put(context.Background(), "http://127.0.0.1:1/object?X-Amz-Signature=topsecret", http.Header{}, strings.NewReader("x"), 1)
	if err == nil || strings.Contains(err.Error(), "topsecret") {
		t.Fatalf("err %v", err)
	}
}

func TestDoctorSaysWhyWhenTheAPIDescriptionIsUnreadable(t *testing.T) {
	server := doctorSpecServer(t, func([]byte) []byte { return []byte(`{"info":{"version":"1"}}`) }, true)
	got := run(map[string]string{"REELBOLT_URL": server.URL, "REELBOLT_API_KEY": "rbk_secretvalue"}, "doctor", "--json")
	if got.code != 0 || !strings.Contains(got.stdout, `"compatible":false`) || !strings.Contains(got.stdout, `"reason"`) {
		t.Fatalf("exit %d out %q", got.code, got.stdout)
	}
}

func TestUploadIdempotencyKeyDependsOnTheNameAndMimeType(t *testing.T) {
	root := payloadRoot(t)
	if err := os.WriteFile(filepath.Join(root, "c.bin"), []byte("same"), 0o600); err != nil {
		t.Fatal(err)
	}
	keyFor := func(extra ...string) string {
		server := newVerbServer(t)
		server.respond = func(r *http.Request, body []byte) (int, string) {
			switch {
			case r.Method == "PUT":
				return 200, ""
			case strings.HasSuffix(r.URL.Path, "/files/uploads"):
				return 201, uploadReply(server.URL, "single")
			default:
				return 201, `{"id":"f"}`
			}
		}
		args := append([]string{"--payload-root", root, "files", "upload", "c.bin", "--project", "p"}, extra...)
		if got := run(server.env(), args...); got.code != 0 {
			t.Fatalf("exit %d %q", got.code, got.stderr)
		}
		return server.requests[0].header.Get("Idempotency-Key")
	}
	first, again := keyFor("--name", "one.bin"), keyFor("--name", "one.bin")
	other, mime := keyFor("--name", "two.bin"), keyFor("--name", "one.bin", "--mime-type", "video/mp4")
	if first != again || first == other || first == mime || other == mime {
		t.Fatalf("keys %q %q %q %q", first, again, other, mime)
	}
}

func TestTimelineOpsApplyNeedsBaseRevisionAndSurfacesAStaleRevision(t *testing.T) {
	server := newVerbServer(t)
	missing := run(server.env(), "timelines", "ops-apply", "--project", "p", "--timeline", "t", "--body", `{"ops":[]}`)
	if missing.code != exitcode.Usage || !strings.Contains(missing.stderr, "base_revision_required") || len(server.requests) != 0 {
		t.Fatalf("exit %d %q", missing.code, missing.stderr)
	}
	ok := run(server.env(), "timelines", "ops-apply", "--project", "p", "--timeline", "t", "--body", `{"baseRevision":3,"ops":[]}`)
	if ok.code != 0 || server.last(t).path != "/api/public/v1/projects/p/timelines/t/ops" || server.last(t).method != "POST" {
		t.Fatalf("exit %d %q", ok.code, ok.stderr)
	}
	server.respond = func(*http.Request, []byte) (int, string) {
		return 409, `{"error":{"code":"stale_revision","message":"changed","currentRevision":7}}`
	}
	stale := run(server.env(), "--json", "timelines", "ops-apply", "--project", "p", "--timeline", "t", "--body", `{"baseRevision":3,"ops":[]}`)
	if stale.code != exitcode.Refused || !strings.Contains(stale.stdout, "stale_revision") || !strings.Contains(stale.stdout, `"currentRevision":7`) {
		t.Fatalf("exit %d out %q", stale.code, stale.stdout)
	}
}

func TestMediaBeatsRefusesWithNamedCodeUntilAnalysisExists(t *testing.T) {
	server := newVerbServer(t)
	server.respond = func(*http.Request, []byte) (int, string) {
		return 409, `{"error":{"code":"analysis_not_ready","message":"not analysed yet"}}`
	}
	got := run(server.env(), "media", "beats", "--project", "p", "--media-ref", "m1")
	if got.code != exitcode.Refused || !strings.Contains(got.stderr, "analysis_not_ready") || len(server.requests) != 1 {
		t.Fatalf("exit %d %q sent %d", got.code, got.stderr, len(server.requests))
	}
	if server.requests[0].path != "/api/public/v1/projects/p/media/m1/beats" {
		t.Fatalf("path %q", server.requests[0].path)
	}
}

func TestNewVerbsReachTheirRoutes(t *testing.T) {
	cases := []struct {
		args         []string
		method, path string
	}{
		{[]string{"workflows", "update", "--project", "p", "--workflow", "w", "--body", `{"name":"n"}`}, "PATCH", "/api/public/v1/projects/p/workflows/w"},
		{[]string{"media", "events-list", "--project", "p"}, "GET", "/api/public/v1/projects/p/media/video-events"},
		{[]string{"timelines", "renders-link", "--project", "p", "--timeline", "t", "--execution", "e"}, "POST", "/api/public/v1/projects/p/timelines/t/renders/e/output/link"},
		{[]string{"timelines", "renders-output-link-create", "--project", "p", "--timeline", "t", "--execution", "e"}, "POST", "/api/public/v1/projects/p/timelines/t/renders/e/output/link"},
	}
	for _, tc := range cases {
		server := newVerbServer(t)
		got := run(server.env(), tc.args...)
		if got.code != 0 || server.last(t).method != tc.method || server.last(t).path != tc.path {
			t.Fatalf("%v: exit %d %q sent %+v", tc.args, got.code, got.stderr, server.requests)
		}
	}
}

func TestUnsignedCommandFailsBeforeItSendsARequest(t *testing.T) {
	server := newVerbServer(t)
	var stdout, stderr bytes.Buffer
	code := Execute([]string{"me", "get"}, Env{
		Stdout: &stdout, Stderr: &stderr,
		Getenv: func(name string) string {
			switch name {
			case "REELBOLT_URL":
				return server.URL
			case "REELBOLT_NO_KEYRING":
				return "1"
			case "REELBOLT_CONFIG_DIR":
				return filepath.Join(t.TempDir(), "cfg")
			}
			return ""
		},
	})
	if code != exitcode.Auth || !strings.Contains(stderr.String(), "not_signed_in") {
		t.Fatalf("exit %d stderr %q", code, stderr.String())
	}
	for _, request := range server.requests {
		if request.path == "/api/public/v1/me" {
			t.Fatalf("a request went out while unsigned: %+v", request)
		}
	}
}
