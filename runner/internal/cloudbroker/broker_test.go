package cloudbroker

import (
	"crypto/ed25519"
	"crypto/rand"
	"errors"
	"io"
	"net"
	"net/http"
	"net/http/httptest"
	"strings"
	"sync"
	"testing"
	"time"

	"github.com/ReelBolt/reelbolt/runner/internal/deviceapi"
)

type seen struct {
	method string
	path   string
	header http.Header
	body   string
}

type fakeHosted struct {
	mu     sync.Mutex
	calls  []seen
	status int
	server *httptest.Server
}

func newFakeHosted(t *testing.T) *fakeHosted {
	t.Helper()
	f := &fakeHosted{status: http.StatusOK}
	f.server = httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		b, _ := io.ReadAll(r.Body)
		f.mu.Lock()
		f.calls = append(f.calls, seen{r.Method, r.URL.RequestURI(), r.Header.Clone(), string(b)})
		status := f.status
		f.mu.Unlock()
		if strings.HasSuffix(r.URL.Path, "/result") {
			w.Header().Set("Content-Type", "audio/mpeg")
			w.Header().Set("Set-Cookie", "a=b")
			w.WriteHeader(status)
			_, _ = w.Write([]byte("AUDIOBYTES"))
			return
		}
		w.Header().Set("Content-Type", "application/json")
		w.WriteHeader(status)
		_, _ = w.Write([]byte(`{"ok":true}`))
	}))
	t.Cleanup(f.server.Close)
	return f
}

func (f *fakeHosted) last() seen {
	f.mu.Lock()
	defer f.mu.Unlock()
	return f.calls[len(f.calls)-1]
}

func (f *fakeHosted) count() int {
	f.mu.Lock()
	defer f.mu.Unlock()
	return len(f.calls)
}

func startBroker(t *testing.T, f *fakeHosted) *Broker {
	t.Helper()
	return startBrokerLimits(t, f, defaultLimits)
}

func startBrokerLimits(t *testing.T, f *fakeHosted, l limits) *Broker {
	t.Helper()
	_, priv, err := ed25519.GenerateKey(rand.Reader)
	if err != nil {
		t.Fatal(err)
	}
	b, err := start(func() (*deviceapi.Client, error) {
		return deviceapi.New(f.server.URL, "device-1", priv), nil
	}, nil, l)
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(b.Close)
	return b
}

func call(t *testing.T, b *Broker, method, path, body string, headers map[string]string) (*http.Response, string) {
	t.Helper()
	req, err := http.NewRequestWithContext(t.Context(), method, b.URL()+path, strings.NewReader(body))
	if err != nil {
		t.Fatal(err)
	}
	req.Header.Set("Authorization", "Bearer "+b.Token())
	for k, v := range headers {
		req.Header.Set(k, v)
	}
	resp, err := http.DefaultClient.Do(req)
	if err != nil {
		t.Fatal(err)
	}
	defer resp.Body.Close()
	raw, _ := io.ReadAll(resp.Body)
	return resp, string(raw)
}

func TestListensOnLoopbackOnly(t *testing.T) {
	b := startBroker(t, newFakeHosted(t))
	host, port, err := net.SplitHostPort(strings.TrimPrefix(b.URL(), "http://"))
	if err != nil || host != "127.0.0.1" || port == "0" || port == "" {
		t.Fatalf("got %q", b.URL())
	}
}

func TestTokensAreRandomPerBroker(t *testing.T) {
	f := newFakeHosted(t)
	a, b := startBroker(t, f), startBroker(t, f)
	if a.Token() == b.Token() || len(a.Token()) < 40 {
		t.Fatal("tokens must be long and unique")
	}
}

func TestRejectsMissingAndWrongToken(t *testing.T) {
	f := newFakeHosted(t)
	b := startBroker(t, f)
	for _, auth := range []string{"", "Bearer wrong", "Basic " + b.Token(), b.Token()} {
		req, _ := http.NewRequestWithContext(t.Context(), http.MethodGet, b.URL()+"/api/v1/device/cloud/account", nil)
		if auth != "" {
			req.Header.Set("Authorization", auth)
		}
		resp, err := http.DefaultClient.Do(req)
		if err != nil {
			t.Fatal(err)
		}
		resp.Body.Close()
		if resp.StatusCode != http.StatusUnauthorized {
			t.Fatalf("auth %q: status %d", auth, resp.StatusCode)
		}
	}
	if f.count() != 0 {
		t.Fatal("an unauthorised request reached the hosted API")
	}
}

func TestForwardsAllowedRoutesSignedAsDevice(t *testing.T) {
	f := newFakeHosted(t)
	b := startBroker(t, f)
	cases := []struct{ method, path, body string }{
		{http.MethodGet, "/api/v1/device/cloud/account", ""},
		{http.MethodPost, "/api/v1/device/cloud/speech/estimate", `{"text":"hi"}`},
		{http.MethodPost, "/api/v1/device/cloud/speech/start", `{"text":"hi","acceptCredits":3}`},
		{http.MethodPost, "/api/v1/device/cloud/video/estimate", `{"prompt":"x"}`},
		{http.MethodPost, "/api/v1/device/cloud/video/start", `{"prompt":"x","acceptCredits":9}`},
		{http.MethodPost, "/api/v1/device/cloud/image/estimate", `{"prompt":"x"}`},
		{http.MethodPost, "/api/v1/device/cloud/image/start", `{"prompt":"x","acceptCredits":2}`},
		{http.MethodGet, "/api/v1/device/cloud/jobs/job_1", ""},
		{http.MethodPost, "/api/v1/device/cloud/jobs/job_1/cancel", ""},
	}
	for _, c := range cases {
		resp, _ := call(t, b, c.method, c.path, c.body, nil)
		if resp.StatusCode != http.StatusOK {
			t.Fatalf("%s %s: %d", c.method, c.path, resp.StatusCode)
		}
		got := f.last()
		if got.method != c.method || got.path != c.path || got.body != c.body {
			t.Fatalf("forwarded %+v", got)
		}
		if got.header.Get(deviceapi.HeaderDevice) != "device-1" || got.header.Get(deviceapi.HeaderSignature) == "" {
			t.Fatalf("not signed as the device: %v", got.header)
		}
	}
}

func TestStreamsResultBytesAndDropsOtherHeaders(t *testing.T) {
	f := newFakeHosted(t)
	b := startBroker(t, f)
	resp, body := call(t, b, http.MethodGet, "/api/v1/device/cloud/jobs/job_1/result", "", nil)
	if body != "AUDIOBYTES" || resp.Header.Get("Content-Type") != "audio/mpeg" {
		t.Fatalf("got %q %q", body, resp.Header.Get("Content-Type"))
	}
	if resp.Header.Get("Set-Cookie") != "" {
		t.Fatal("upstream cookie leaked to the engine")
	}
}

func TestDoesNotForwardEngineHeaders(t *testing.T) {
	f := newFakeHosted(t)
	b := startBroker(t, f)
	call(t, b, http.MethodGet, "/api/v1/device/cloud/account", "", map[string]string{
		"Cookie": "s=1", "X-Forwarded-For": "1.2.3.4", "X-Custom": "y", "X-ReelBolt-Device": "attacker",
	})
	h := f.last().header
	for _, name := range []string{"Cookie", "X-Forwarded-For", "X-Custom"} {
		if h.Get(name) != "" {
			t.Fatalf("%s was forwarded", name)
		}
	}
	if h.Get("Authorization") != "" {
		t.Fatal("the broker token was forwarded")
	}
	if h.Get(deviceapi.HeaderDevice) != "device-1" {
		t.Fatalf("device header = %q", h.Get(deviceapi.HeaderDevice))
	}
}

func TestRefusesOtherPathsMethodsAndQueries(t *testing.T) {
	f := newFakeHosted(t)
	b := startBroker(t, f)
	cases := []struct {
		method, path string
		want         int
	}{
		{http.MethodGet, "/api/v1/device/me", 404},
		{http.MethodGet, "/api/v1/device/folders", 404},
		{http.MethodGet, "/api/v1/device/cloud/", 404},
		{http.MethodGet, "/api/v1/device/cloud/../me", 404},
		{http.MethodGet, "/api/v1/device/cloud/account/extra", 404},
		{http.MethodGet, "/api/v1/device/cloud/jobs/a%2Fb", 404},
		{http.MethodGet, "/api/v1/device/cloud/jobs/a/b", 404},
		{http.MethodPost, "/api/v1/device/cloud/image/other", 404},
		{http.MethodPost, "/api/v1/device/cloud/images/start", 404},
		{http.MethodDelete, "/api/v1/device/cloud/account", 405},
		{http.MethodGet, "/api/v1/device/cloud/speech/start", 405},
		{http.MethodPost, "/api/v1/device/cloud/jobs/job_1/result", 405},
		{http.MethodGet, "/api/v1/device/cloud/account?x=1", 404},
	}
	for _, c := range cases {
		resp, _ := call(t, b, c.method, c.path, "", nil)
		if resp.StatusCode != c.want {
			t.Fatalf("%s %s: got %d want %d", c.method, c.path, resp.StatusCode, c.want)
		}
	}
	if f.count() != 0 {
		t.Fatal("a refused request reached the hosted API")
	}
}

func TestSignedOutAnswersNamedMessage(t *testing.T) {
	b, err := Start(func() (*deviceapi.Client, error) { return nil, errors.New("not paired") }, nil)
	if err != nil {
		t.Fatal(err)
	}
	defer b.Close()
	resp, body := call(t, b, http.MethodGet, "/api/v1/device/cloud/account", "", nil)
	if resp.StatusCode != http.StatusUnauthorized || !strings.Contains(body, CodeNotSignedIn) || !strings.Contains(body, MessageNotSignedIn) {
		t.Fatalf("got %d %s", resp.StatusCode, body)
	}
}

func TestUpstreamRejectionBecomesNamedMessage(t *testing.T) {
	f := newFakeHosted(t)
	f.status = http.StatusUnauthorized
	b := startBroker(t, f)
	resp, body := call(t, b, http.MethodGet, "/api/v1/device/cloud/account", "", nil)
	if resp.StatusCode != http.StatusUnauthorized || !strings.Contains(body, CodeDeviceNotAccepts) {
		t.Fatalf("got %d %s", resp.StatusCode, body)
	}
}

func TestUpstreamRefusalsPassThrough(t *testing.T) {
	f := newFakeHosted(t)
	f.status = http.StatusPaymentRequired
	b := startBroker(t, f)
	resp, body := call(t, b, http.MethodPost, "/api/v1/device/cloud/speech/start", `{"text":"x"}`, nil)
	if resp.StatusCode != http.StatusPaymentRequired || body != `{"ok":true}` {
		t.Fatalf("got %d %s", resp.StatusCode, body)
	}
}

func TestOversizedBodyRefused(t *testing.T) {
	f := newFakeHosted(t)
	b := startBroker(t, f)
	resp, _ := call(t, b, http.MethodPost, "/api/v1/device/cloud/speech/estimate", strings.Repeat("a", deviceapi.MaxBodyBytes+10), nil)
	if resp.StatusCode != http.StatusRequestEntityTooLarge || f.count() != 0 {
		t.Fatalf("got %d", resp.StatusCode)
	}
}

func TestCloseStopsListening(t *testing.T) {
	b := startBroker(t, newFakeHosted(t))
	addr := strings.TrimPrefix(b.URL(), "http://")
	b.Close()
	if c, err := (&net.Dialer{}).DialContext(t.Context(), "tcp", addr); err == nil {
		c.Close()
		t.Fatal("still listening after Close")
	}
}

func startWithHandler(t *testing.T, h http.HandlerFunc, l limits) *Broker {
	t.Helper()
	f := &fakeHosted{status: http.StatusOK}
	f.server = httptest.NewServer(h)
	t.Cleanup(f.server.Close)
	return startBrokerLimits(t, f, l)
}

func TestDeclaredOversizedResultRefusedByName(t *testing.T) {
	b := startWithHandler(t, func(w http.ResponseWriter, r *http.Request) {
		_, _ = w.Write([]byte(strings.Repeat("x", 100)))
	}, limits{maxBytes: 10, header: time.Second, idle: time.Second, total: time.Minute})
	resp, body := call(t, b, http.MethodGet, "/api/v1/device/cloud/jobs/job_1/result", "", nil)
	if resp.StatusCode != http.StatusBadGateway || !strings.Contains(body, CodeResponseTooLarge) {
		t.Fatalf("got %d %q", resp.StatusCode, body)
	}
}

func TestStreamedOversizedResultIsCutOff(t *testing.T) {
	b := startWithHandler(t, func(w http.ResponseWriter, r *http.Request) {
		fl := w.(http.Flusher)
		for i := 0; i < 50; i++ {
			_, _ = w.Write([]byte(strings.Repeat("x", 100)))
			fl.Flush()
		}
	}, limits{maxBytes: 1000, header: time.Second, idle: time.Second, total: time.Minute})
	req, _ := http.NewRequestWithContext(t.Context(), http.MethodGet, b.URL()+"/api/v1/device/cloud/jobs/job_1/result", nil)
	req.Header.Set("Authorization", "Bearer "+b.Token())
	resp, err := http.DefaultClient.Do(req)
	if err != nil {
		t.Fatal(err)
	}
	defer resp.Body.Close()
	raw, rerr := io.ReadAll(resp.Body)
	if rerr == nil || len(raw) > 1000 {
		t.Fatalf("read %d bytes, err %v", len(raw), rerr)
	}
}

func TestStalledResultIsCutOff(t *testing.T) {
	b := startWithHandler(t, func(w http.ResponseWriter, r *http.Request) {
		_, _ = w.Write([]byte("part"))
		w.(http.Flusher).Flush()
		select {
		case <-r.Context().Done():
		case <-time.After(5 * time.Second):
		}
	}, limits{maxBytes: 1 << 20, header: time.Second, idle: 200 * time.Millisecond, total: time.Minute})
	req, _ := http.NewRequestWithContext(t.Context(), http.MethodGet, b.URL()+"/api/v1/device/cloud/jobs/job_1/result", nil)
	req.Header.Set("Authorization", "Bearer "+b.Token())
	start := time.Now()
	resp, err := http.DefaultClient.Do(req)
	if err != nil {
		t.Fatal(err)
	}
	defer resp.Body.Close()
	_, rerr := io.ReadAll(resp.Body)
	if rerr == nil || time.Since(start) > 3*time.Second {
		t.Fatalf("stall not cut off: %v after %v", rerr, time.Since(start))
	}
}

func TestSlowHeadersAnswerUnreachable(t *testing.T) {
	b := startWithHandler(t, func(w http.ResponseWriter, r *http.Request) {
		select {
		case <-r.Context().Done():
		case <-time.After(5 * time.Second):
		}
	}, limits{maxBytes: 1 << 20, header: 200 * time.Millisecond, idle: time.Second, total: time.Minute})
	resp, body := call(t, b, http.MethodGet, "/api/v1/device/cloud/account", "", nil)
	if resp.StatusCode != http.StatusBadGateway || !strings.Contains(body, CodeUnreachable) {
		t.Fatalf("got %d %q", resp.StatusCode, body)
	}
}
