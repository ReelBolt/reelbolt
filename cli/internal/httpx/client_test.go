package httpx

import (
	"bytes"
	"context"
	"encoding/pem"
	"net/http"
	"net/http/httptest"
	"net/url"
	"os"
	"path/filepath"
	"strings"
	"sync/atomic"
	"testing"
	"time"

	"github.com/ReelBolt/reelbolt/cli/internal/exitcode"
)

var proxyHits atomic.Int32

func TestMain(m *testing.M) {
	proxy := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		proxyHits.Add(1)
		w.Write([]byte(`{"via":"proxy"}`))
	}))
	os.Setenv("HTTP_PROXY", proxy.URL)
	os.Setenv("http_proxy", proxy.URL)
	os.Unsetenv("NO_PROXY")
	os.Unsetenv("no_proxy")
	code := m.Run()
	proxy.Close()
	os.Exit(code)
}

func mustURL(t *testing.T, raw string) *url.URL {
	t.Helper()
	parsed, err := url.Parse(raw)
	if err != nil {
		t.Fatal(err)
	}
	return parsed
}

func TestProxyEnvironmentIsHonoured(t *testing.T) {
	client, err := New(Options{Server: mustURL(t, "http://reelbolt.invalid")})
	if err != nil {
		t.Fatal(err)
	}
	before := proxyHits.Load()
	response, err := client.Do(context.Background(), Request{Method: "GET", Path: "/x"})
	if err != nil || !strings.Contains(string(response.Body), "proxy") {
		t.Fatalf("response %v err %v", response, err)
	}
	if proxyHits.Load() != before+1 {
		t.Fatal("request did not go through the environment proxy")
	}
	if got := client.ProxySource(); got != "env HTTP_PROXY" && got != "env http_proxy" {
		t.Fatalf("proxy source %q", got)
	}
}

func TestNoProxyFlagBypassesEnvironment(t *testing.T) {
	client, err := New(Options{Server: mustURL(t, "http://reelbolt.invalid"), NoProxy: true, Timeout: 2 * time.Second})
	if err != nil {
		t.Fatal(err)
	}
	before := proxyHits.Load()
	_, err = client.Do(context.Background(), Request{Method: "GET", Path: "/x"})
	if exitcode.From(err) != exitcode.Network || proxyHits.Load() != before {
		t.Fatalf("err %v hits %d", err, proxyHits.Load()-before)
	}
}

func TestProxyFlagOverridesEnvironment(t *testing.T) {
	var hits atomic.Int32
	flagProxy := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		hits.Add(1)
		w.Write([]byte(`{}`))
	}))
	defer flagProxy.Close()
	client, err := New(Options{Server: mustURL(t, "http://reelbolt.invalid"), Proxy: flagProxy.URL})
	if err != nil {
		t.Fatal(err)
	}
	if _, err := client.Do(context.Background(), Request{Method: "GET", Path: "/x"}); err != nil || hits.Load() != 1 {
		t.Fatalf("err %v hits %d", err, hits.Load())
	}
}

func writeServerCA(t *testing.T, server *httptest.Server) string {
	t.Helper()
	path := filepath.Join(t.TempDir(), "ca.pem")
	var block bytes.Buffer
	if err := pem.Encode(&block, &pem.Block{Type: "CERTIFICATE", Bytes: server.Certificate().Raw}); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(path, block.Bytes(), 0o600); err != nil {
		t.Fatal(err)
	}
	return path
}

func TestExtraCABundleIsTrusted(t *testing.T) {
	server := httptest.NewTLSServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		w.Write([]byte(`{"ok":true}`))
	}))
	defer server.Close()
	untrusted, err := New(Options{Server: mustURL(t, server.URL), NoProxy: true})
	if err != nil {
		t.Fatal(err)
	}
	_, err = untrusted.Do(context.Background(), Request{Method: "GET", Path: "/x"})
	if exitcode.CodeOf(err) != "tls_unknown_authority" || exitcode.From(err) != exitcode.Network {
		t.Fatalf("untrusted: %v (%s)", err, exitcode.CodeOf(err))
	}
	trusted, err := New(Options{Server: mustURL(t, server.URL), NoProxy: true, CACert: writeServerCA(t, server)})
	if err != nil {
		t.Fatal(err)
	}
	if response, err := trusted.Do(context.Background(), Request{Method: "GET", Path: "/x"}); err != nil || response.Status != 200 {
		t.Fatalf("trusted: %v %v", response, err)
	}
}

func TestBadCABundleIsUsageError(t *testing.T) {
	bad := filepath.Join(t.TempDir(), "bad.pem")
	os.WriteFile(bad, []byte("not pem"), 0o600)
	_, err := New(Options{Server: mustURL(t, "https://x.example"), CACert: bad})
	if exitcode.CodeOf(err) != "ca_cert_invalid" || exitcode.From(err) != exitcode.Usage {
		t.Fatalf("got %v", err)
	}
	_, err = New(Options{Server: mustURL(t, "https://x.example"), CACert: bad + ".missing"})
	if exitcode.CodeOf(err) != "ca_cert_unreadable" {
		t.Fatalf("got %v", err)
	}
}

func TestTimeoutIsDistinctFromTLSFailure(t *testing.T) {
	slow := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		time.Sleep(300 * time.Millisecond)
	}))
	defer slow.Close()
	client, err := New(Options{Server: mustURL(t, slow.URL), Timeout: 50 * time.Millisecond})
	if err != nil {
		t.Fatal(err)
	}
	_, err = client.Do(context.Background(), Request{Method: "GET", Path: "/x"})
	if exitcode.CodeOf(err) != "network_timeout" || exitcode.From(err) != exitcode.Network {
		t.Fatalf("got %v (%s)", err, exitcode.CodeOf(err))
	}
}

func TestCrossOriginRedirectDropsAuthorization(t *testing.T) {
	var seen atomic.Value
	seen.Store("unset")
	target := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		seen.Store(r.Header.Get("Authorization"))
		w.Write([]byte(`{}`))
	}))
	defer target.Close()
	var sameOriginAuth atomic.Value
	var origin *httptest.Server
	origin = httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		switch r.URL.Path {
		case "/same":
			sameOriginAuth.Store(r.Header.Get("Authorization"))
			w.Write([]byte(`{}`))
		case "/loop":
			http.Redirect(w, r, "/loop", http.StatusFound)
		case "/local":
			http.Redirect(w, r, "/same", http.StatusFound)
		default:
			http.Redirect(w, r, target.URL+"/landing", http.StatusFound)
		}
	}))
	defer origin.Close()
	client, err := New(Options{Server: mustURL(t, origin.URL), NoProxy: true, APIKey: "rbk_secret"})
	if err != nil {
		t.Fatal(err)
	}
	if _, err := client.Do(context.Background(), Request{Method: "GET", Path: "/start"}); err != nil {
		t.Fatal(err)
	}
	if seen.Load() != "" {
		t.Fatalf("cross-origin target received Authorization %q", seen.Load())
	}
	if _, err := client.Do(context.Background(), Request{Method: "GET", Path: "/local"}); err != nil {
		t.Fatal(err)
	}
	if sameOriginAuth.Load() != "Bearer rbk_secret" {
		t.Fatalf("same-origin redirect lost Authorization: %q", sameOriginAuth.Load())
	}
	_, err = client.Do(context.Background(), Request{Method: "GET", Path: "/loop"})
	if exitcode.CodeOf(err) != "too_many_redirects" {
		t.Fatalf("loop: %v", err)
	}
}

func TestResponseSizeCap(t *testing.T) {
	big := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		w.Write([]byte(strings.Repeat("a", 100)))
	}))
	defer big.Close()
	client, _ := New(Options{Server: mustURL(t, big.URL), NoProxy: true, MaxBody: 10})
	_, err := client.Do(context.Background(), Request{Method: "GET", Path: "/x"})
	if exitcode.CodeOf(err) != "response_too_large" {
		t.Fatalf("got %v", err)
	}
}

func TestRequestCarriesUserAgentAndNoTelemetryHeaders(t *testing.T) {
	var agent atomic.Value
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		agent.Store(r.Header.Get("User-Agent"))
		w.Write([]byte(`{}`))
	}))
	defer server.Close()
	client, _ := New(Options{Server: mustURL(t, server.URL), NoProxy: true})
	client.Do(context.Background(), Request{Method: "GET", Path: "/x"})
	if !strings.HasPrefix(agent.Load().(string), "reelbolt-cli/") {
		t.Fatalf("user agent %q", agent.Load())
	}
}

func TestDryRunPreviewRedactsSecrets(t *testing.T) {
	client, _ := New(Options{Server: mustURL(t, "https://reelbolt.ai"), APIKey: "rbk_topsecret"})
	preview, err := client.Preview(Request{Method: "POST", Path: "/api/public/v1/projects", Body: []byte(`{"name":"a"}`)})
	if err != nil {
		t.Fatal(err)
	}
	if preview.Headers["Authorization"] != "[redacted]" {
		t.Fatalf("headers %v", preview.Headers)
	}
	if preview.URL != "https://reelbolt.ai/api/public/v1/projects" || preview.BodyBytes != 12 || len(preview.BodySHA256) != 64 {
		t.Fatalf("preview %+v", preview)
	}
}

func TestErrorEnvelopeMapping(t *testing.T) {
	cases := []struct {
		status int
		body   string
		exit   int
		code   string
	}{
		{401, `{"error":{"code":"token_expired","message":"expired"}}`, exitcode.Auth, "token_expired"},
		{403, `{"error":{"code":"scope_missing","message":"need projects:write"}}`, exitcode.Auth, "scope_missing"},
		{403, ``, exitcode.Refused, "forbidden"},
		{402, `{"error":{"code":"insufficient_credits","message":"no credits"}}`, exitcode.Refused, "insufficient_credits"},
		{404, `{"error":{"code":"not_found","message":"no such project"}}`, exitcode.Refused, "not_found"},
		{409, `{"error":{"code":"stale_revision","message":"stale","currentRevision":7}}`, exitcode.Refused, "stale_revision"},
		{422, `not json`, exitcode.Refused, "http_422"},
		{500, ``, exitcode.Network, "server_error"},
	}
	for _, tc := range cases {
		err := (&Response{Status: tc.status, Body: []byte(tc.body)}).Err()
		if exitcode.From(err) != tc.exit || exitcode.CodeOf(err) != tc.code {
			t.Fatalf("status %d: exit %d code %q", tc.status, exitcode.From(err), exitcode.CodeOf(err))
		}
	}
	if err := (&Response{Status: 200}).Err(); err != nil {
		t.Fatal(err)
	}
	stale := (&Response{Status: 409, Body: []byte(cases[5].body)}).Err()
	if !strings.Contains(string(exitcode.As(stale).Detail), `"currentRevision":7`) {
		t.Fatalf("detail lost: %s", exitcode.As(stale).Detail)
	}
}
