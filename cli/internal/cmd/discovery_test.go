package cmd

import (
	"bytes"
	"encoding/json"
	"io"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"testing"

	"github.com/ReelBolt/reelbolt/cli/internal/exitcode"
)

type stubServer struct {
	*httptest.Server
	mu         sync.Mutex
	spec       []byte
	index      []byte
	callStatus int
	callBody   string
	last       *http.Request
	lastBody   []byte
}

func newStub(t *testing.T) *stubServer {
	t.Helper()
	spec, err := os.ReadFile("../openapi/testdata/stub.json")
	if err != nil {
		t.Fatal(err)
	}
	stub := &stubServer{spec: spec, callStatus: 200, callBody: `{"items":[]}`}
	stub.index = []byte(`{"version":1,"generatedFrom":"sha256:x","operations":[
{"name":"widgets.list","command":"reelbolt api call widgets.list","summary":"List widgets","method":"GET","path":"/api/public/v1/widgets","scopes":["widgets.read"],"docs":""},
{"name":"widgets.create","command":"reelbolt api call widgets.create","summary":"Create a widget","method":"POST","path":"/api/public/v1/widgets","scopes":["widgets.write"],"docs":""}],
"pages":[{"title":"Widgets guide","summary":"How widgets work","url":"/docs/api/widgets"}]}`)
	stub.Server = httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		stub.mu.Lock()
		defer stub.mu.Unlock()
		switch r.URL.Path {
		case "/api/public/v1/openapi.json":
			w.Write(stub.spec)
		case "/docs/api/index.json":
			if stub.index == nil {
				http.NotFound(w, r)
				return
			}
			w.Write(stub.index)
		default:
			stub.last = r.Clone(r.Context())
			stub.lastBody, _ = io.ReadAll(r.Body)
			w.WriteHeader(stub.callStatus)
			io.WriteString(w, stub.callBody)
		}
	}))
	t.Cleanup(stub.Close)
	return stub
}

func (s *stubServer) env() map[string]string {
	return map[string]string{"REELBOLT_URL": s.URL, "REELBOLT_API_KEY": "rbk_secretvalue"}
}

func TestAPIListFollowsTheLiveSpec(t *testing.T) {
	stub := newStub(t)
	first := run(stub.env(), "api", "list")
	if first.code != 0 || !strings.Contains(first.stdout, "widgets.list  GET /api/public/v1/widgets  widgets.read") {
		t.Fatalf("list = %d %q %q", first.code, first.stdout, first.stderr)
	}
	stub.spec = bytes.ReplaceAll(stub.spec, []byte("/api/public/v1/widgets"), []byte("/api/public/v1/gadgets"))
	second := run(stub.env(), "api", "list")
	if !strings.Contains(second.stdout, "gadgets.list") || strings.Contains(second.stdout, "widgets.list") {
		t.Fatalf("list after spec change = %q", second.stdout)
	}
}

func TestSchemaFollowsTheLiveSpec(t *testing.T) {
	stub := newStub(t)
	first := run(stub.env(), "schema", "widgets.create")
	if first.code != 0 {
		t.Fatalf("schema = %d %q", first.code, first.stderr)
	}
	var envelope struct {
		OK     bool `json:"ok"`
		Result struct {
			Method string          `json:"method"`
			Body   json.RawMessage `json:"body"`
		} `json:"result"`
	}
	if err := json.Unmarshal([]byte(first.stdout), &envelope); err != nil {
		t.Fatalf("not JSON when piped: %q", first.stdout)
	}
	if envelope.Result.Method != "POST" || !strings.Contains(string(envelope.Result.Body), `"name"`) {
		t.Fatalf("schema result = %s", first.stdout)
	}
	stub.spec = bytes.ReplaceAll(stub.spec, []byte(`"name": {"type": "string"}`), []byte(`"title": {"type": "string"}`))
	second := run(stub.env(), "schema", "widgets.create")
	if strings.Contains(second.stdout, `"name":{"type"`) || !strings.Contains(second.stdout, `"title"`) {
		t.Fatalf("schema after spec change = %q", second.stdout)
	}
	unknown := run(stub.env(), "schema", "nothing.here")
	if unknown.code != exitcode.Usage || !strings.Contains(unknown.stderr, "unknown_operation") {
		t.Fatalf("unknown operation = %d %q", unknown.code, unknown.stderr)
	}
}

func TestSearchFollowsTheIndexAndPrintsNextCommands(t *testing.T) {
	stub := newStub(t)
	out := run(stub.env(), "search", "create a widget")
	if out.code != 0 || !strings.Contains(out.stdout, `"next":"reelbolt schema widgets.create"`) {
		t.Fatalf("search = %d %q", out.code, out.stdout)
	}
	stub.index = bytes.ReplaceAll(stub.index, []byte("Create a widget"), []byte("Build a gizmo"))
	changed := run(stub.env(), "search", "gizmo")
	if !strings.Contains(changed.stdout, "Build a gizmo") {
		t.Fatalf("search after index change = %q", changed.stdout)
	}
	none := run(stub.env(), "search", "zzzz")
	if none.code != 0 || !strings.Contains(none.stdout, `"tools":[]`) || !strings.Contains(none.stdout, `"docs":[]`) {
		t.Fatalf("no hits = %d %q", none.code, none.stdout)
	}
	docs := run(stub.env(), "docs", "widgets guide")
	if docs.code != 0 || !strings.Contains(docs.stdout, "/docs/api/widgets") {
		t.Fatalf("docs = %d %q", docs.code, docs.stdout)
	}
}

func TestSearchWithoutIndexExitsFiveWithNamedCode(t *testing.T) {
	stub := newStub(t)
	stub.index = nil
	out := run(stub.env(), "search", "widget")
	if out.code != exitcode.Network || !strings.Contains(out.stderr, "index_unreachable") {
		t.Fatalf("search = %d %q", out.code, out.stderr)
	}
}

func TestAPICallSubstitutesAndEncodesParameters(t *testing.T) {
	stub := newStub(t)
	out := run(stub.env(), "api", "call", "RemoveWidget", "--param", "widgetId=a b?c", "--query", "q=x y&z", "--query", "q=2")
	if out.code != 0 {
		t.Fatalf("call = %d %q", out.code, out.stderr)
	}
	if stub.last.Method != "DELETE" || stub.last.URL.EscapedPath() != "/api/public/v1/widgets/a%20b%3Fc" {
		t.Fatalf("path = %s", stub.last.URL.EscapedPath())
	}
	if stub.last.URL.RawQuery != "q=x+y%26z&q=2" {
		t.Fatalf("query = %s", stub.last.URL.RawQuery)
	}
	if stub.last.Header.Get("Authorization") != "Bearer rbk_secretvalue" {
		t.Fatalf("authorization = %q", stub.last.Header.Get("Authorization"))
	}
	missing := run(stub.env(), "api", "call", "widgets.get")
	if missing.code != exitcode.Usage || !strings.Contains(missing.stderr, "missing_param") {
		t.Fatalf("missing = %d %q", missing.code, missing.stderr)
	}
	slash := run(stub.env(), "api", "call", "widgets.get", "--param", "widgetId=a/b")
	if slash.code != exitcode.Usage {
		t.Fatalf("slash = %d", slash.code)
	}
}

func TestAPICallBodySourcesAndIdempotencyKey(t *testing.T) {
	stub := newStub(t)
	call := func(extra ...string) string {
		out := run(stub.env(), append([]string{"api", "call", "widgets.create"}, extra...)...)
		if out.code != 0 {
			t.Fatalf("call = %d %q", out.code, out.stderr)
		}
		return stub.last.Header.Get("Idempotency-Key")
	}
	first := call("--body", `{"name":"a","x":1}`)
	if first == "" || string(stub.lastBody) != `{"name":"a","x":1}` {
		t.Fatalf("key=%q body=%q", first, stub.lastBody)
	}
	if again := call("--body", `{ "name": "a", "x": 1 }`); again != first {
		t.Fatalf("key unstable across whitespace: %q vs %q", again, first)
	}
	if other := call("--body", `{"name":"b"}`); other == first {
		t.Fatal("different body must change the key")
	}
	if override := call("--body", `{"name":"a"}`, "--idempotency-key", "mine-1"); override != "mine-1" {
		t.Fatalf("override = %q", override)
	}
	root := payloadRoot(t)
	if err := os.WriteFile(filepath.Join(root, "body.json"), []byte(`{"name":"a","x":1}`), 0o600); err != nil {
		t.Fatal(err)
	}
	if fromFile := call("--payload-root", root, "--file", "body.json"); fromFile != first {
		t.Fatalf("file key = %q want %q", fromFile, first)
	}
	if get := run(stub.env(), "api", "call", "widgets.list"); get.code != 0 || stub.last.Header.Get("Idempotency-Key") != "" {
		t.Fatal("reads must not carry an idempotency key")
	}
	bad := run(stub.env(), "api", "call", "widgets.create", "--body", "{nope")
	if bad.code != exitcode.Usage || !strings.Contains(bad.stderr, "body_invalid") {
		t.Fatalf("bad body = %d %q", bad.code, bad.stderr)
	}
	both := run(stub.env(), "api", "call", "widgets.create", "--body", "{}", "--stdin")
	if both.code != exitcode.Usage {
		t.Fatalf("conflict = %d", both.code)
	}
}

func TestAPICallStdinBody(t *testing.T) {
	stub := newStub(t)
	var stdout, stderr bytes.Buffer
	code := Execute([]string{"api", "call", "widgets.create", "--stdin"}, Env{
		Stdout: &stdout, Stderr: &stderr, Stdin: strings.NewReader(`{"name":"piped"}`),
		Getenv: func(name string) string { return stub.env()[name] },
	})
	if code != 0 || string(stub.lastBody) != `{"name":"piped"}` {
		t.Fatalf("stdin = %d %q %q", code, stderr.String(), stub.lastBody)
	}
}

func TestAPICallMapsStatusesToExitCodes(t *testing.T) {
	stub := newStub(t)
	cases := map[int]int{401: exitcode.Auth, 403: exitcode.Refused, 409: exitcode.Refused, 503: exitcode.Network}
	for status, want := range cases {
		stub.callStatus = status
		stub.callBody = `{"error":{"code":"nope","message":"refused"}}`
		out := run(stub.env(), "api", "call", "widgets.list")
		if out.code != want || !strings.Contains(out.stderr, "nope") {
			t.Fatalf("status %d = %d %q", status, out.code, out.stderr)
		}
	}
}

func TestAPICallDryRunRedactsAndSendsNothing(t *testing.T) {
	stub := newStub(t)
	out := run(stub.env(), "--dry-run", "api", "call", "widgets.create", "--body", `{"name":"a"}`)
	if out.code != 0 || stub.last != nil {
		t.Fatalf("dry run = %d, sent=%v", out.code, stub.last != nil)
	}
	if strings.Contains(out.stdout+out.stderr, "rbk_secretvalue") || !strings.Contains(out.stdout, "[redacted]") {
		t.Fatalf("dry run output = %q", out.stdout)
	}
}

func payloadRoot(t *testing.T) string {
	t.Helper()
	root, err := os.MkdirTemp(".", "payload-")
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { os.RemoveAll(root) })
	return root
}

func TestPayloadRefusalsGoThroughTheCommand(t *testing.T) {
	stub := newStub(t)
	root := payloadRoot(t)
	write := func(name string, data []byte) {
		path := filepath.Join(root, name)
		if err := os.MkdirAll(filepath.Dir(path), 0o755); err != nil {
			t.Fatal(err)
		}
		if err := os.WriteFile(path, data, 0o600); err != nil {
			t.Fatal(err)
		}
	}
	write("ok.json", []byte(`{"name":"a"}`))
	write("settings.json", []byte(`{"k":1}`))
	write(".aws/credentials", []byte(`{}`))
	write("big.json", bytes.Repeat([]byte(" "), 9<<20))
	outside := filepath.Join(filepath.Dir(root), "outside-"+filepath.Base(root)+".json")
	if err := os.WriteFile(outside, []byte(`{}`), 0o600); err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { os.Remove(outside) })
	linked := os.Symlink(outside, filepath.Join(root, "link.json")) == nil

	refused := func(code string, args ...string) {
		t.Helper()
		argv := append([]string{"api", "call", "widgets.create", "--payload-root", root}, args...)
		out := run(stub.env(), argv...)
		if out.code != exitcode.Usage || !strings.Contains(out.stderr, code) {
			t.Fatalf("%v = %d %q", args, out.code, out.stderr)
		}
		if stub.last != nil {
			t.Fatalf("%v reached the server", args)
		}
	}
	refused("PAYLOAD_PATH_OUTSIDE_ROOT", "--file", "../"+filepath.Base(outside))
	refused("PAYLOAD_CREDENTIAL_PATH_REFUSED", "--file", ".aws/credentials")
	refused("PAYLOAD_TOO_LARGE", "--file", "big.json")
	refused("PAYLOAD_SCALAR_FIELD_REFUSED", "--body", `{"name":"@ok.json"}`)
	if linked {
		refused("PAYLOAD_SYMLINK_REFUSED", "--file", "link.json")
	}

	var stdout, stderr bytes.Buffer
	code := Execute([]string{"api", "call", "widgets.create", "--stdin"}, Env{
		Stdout: &stdout, Stderr: &stderr, Stdin: bytes.NewReader(bytes.Repeat([]byte(" "), 9<<20)),
		Getenv: func(name string) string { return stub.env()[name] },
	})
	if code != exitcode.Usage || !strings.Contains(stderr.String(), "PAYLOAD_TOO_LARGE") || stub.last != nil {
		t.Fatalf("stdin cap = %d %q", code, stderr.String())
	}

	ok := run(stub.env(), "api", "call", "widgets.create", "--payload-root", root, "--body", `{"name":"a","settings":"@settings.json"}`)
	if ok.code != 0 || string(stub.lastBody) != `{"name":"a","settings":{"k":1}}` {
		t.Fatalf("structured @path = %d %q %q", ok.code, ok.stderr, stub.lastBody)
	}
}
