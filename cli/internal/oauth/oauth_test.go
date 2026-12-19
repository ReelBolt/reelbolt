package oauth

import (
	"context"
	"encoding/json"
	"io"
	"net/http"
	"net/http/httptest"
	"net/url"
	"path/filepath"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"time"

	"github.com/ReelBolt/reelbolt/cli/internal/credstore"
	"github.com/ReelBolt/reelbolt/cli/internal/exitcode"
)

type fakeServer struct {
	*httptest.Server
	mu            sync.Mutex
	challenge     string
	refreshValid  string
	refreshCalls  int32
	revokeStatus  int
	revoked       []string
	deviceReplies []string
	deviceCalls   int
	issued        int
}

func newFakeServer(t *testing.T) *fakeServer {
	t.Helper()
	fake := &fakeServer{revokeStatus: http.StatusOK}
	mux := http.NewServeMux()
	mux.HandleFunc("/api/public/v1/oauth/device/code", func(w http.ResponseWriter, r *http.Request) {
		writeJSON(w, http.StatusOK, map[string]any{
			"device_code": "dev-secret", "user_code": "ABCD-1234", "verification_uri": "https://verify.example/device",
			"verification_uri_complete": "https://verify.example/device?c=ABCD-1234", "expires_in": 600, "interval": 5,
		})
	})
	mux.HandleFunc("/api/public/v1/oauth/token", fake.token)
	mux.HandleFunc("/api/public/v1/oauth/revoke", func(w http.ResponseWriter, r *http.Request) {
		_ = r.ParseForm()
		fake.mu.Lock()
		fake.revoked = append(fake.revoked, r.PostForm.Get("token"))
		status := fake.revokeStatus
		fake.mu.Unlock()
		w.WriteHeader(status)
	})
	fake.Server = httptest.NewServer(mux)
	t.Cleanup(fake.Close)
	return fake
}

func writeJSON(w http.ResponseWriter, status int, body any) {
	w.Header().Set("Content-Type", "application/json")
	w.WriteHeader(status)
	_ = json.NewEncoder(w).Encode(body)
}

func (f *fakeServer) mint() map[string]any {
	f.issued++
	return map[string]any{
		"access_token": "access-" + string(rune('a'+f.issued)), "token_type": "Bearer", "expires_in": 3600,
		"refresh_token": "refresh-" + string(rune('a'+f.issued)), "scope": "projects.read files.read",
	}
}

func (f *fakeServer) token(w http.ResponseWriter, r *http.Request) {
	_ = r.ParseForm()
	form := r.PostForm
	f.mu.Lock()
	defer f.mu.Unlock()
	switch form.Get("grant_type") {
	case "authorization_code":
		if Challenge(form.Get("code_verifier")) != f.challenge || form.Get("code") != "the-code" || form.Get("client_id") != "reelbolt-cli" {
			writeJSON(w, http.StatusBadRequest, map[string]string{"error": "invalid_grant"})
			return
		}
		writeJSON(w, http.StatusOK, f.mint())
	case "refresh_token":
		atomic.AddInt32(&f.refreshCalls, 1)
		if form.Get("refresh_token") != f.refreshValid {
			writeJSON(w, http.StatusBadRequest, map[string]string{"error": "invalid_grant"})
			return
		}
		minted := f.mint()
		f.refreshValid = minted["refresh_token"].(string)
		writeJSON(w, http.StatusOK, minted)
	case "urn:ietf:params:oauth:grant-type:device_code":
		reply := "authorization_pending"
		if f.deviceCalls < len(f.deviceReplies) {
			reply = f.deviceReplies[f.deviceCalls]
		}
		f.deviceCalls++
		if reply == "ok" {
			writeJSON(w, http.StatusOK, f.mint())
			return
		}
		writeJSON(w, http.StatusBadRequest, map[string]string{"error": reply})
	default:
		writeJSON(w, http.StatusBadRequest, map[string]string{"error": "unsupported_grant_type"})
	}
}

func (f *fakeServer) client(t *testing.T) (*Client, *[]time.Duration) {
	t.Helper()
	server, _ := url.Parse(f.URL)
	var sleeps []time.Duration
	return &Client{
		Server: server,
		HTTP:   &http.Client{Timeout: 5 * time.Second},
		Sleep:  func(context.Context, time.Duration) error { return nil },
	}, &sleeps
}

func TestServerRefusalsAreTypedAuthErrors(t *testing.T) {
	refusing := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		writeJSON(w, http.StatusUnauthorized, map[string]string{"error": "invalid_client", "error_description": "unknown client"})
	}))
	defer refusing.Close()
	server, _ := url.Parse(refusing.URL)
	client := &Client{Server: server, HTTP: refusing.Client()}
	if _, err := client.Refresh(context.Background(), "r"); exitcode.CodeOf(err) != "invalid_client" || exitcode.From(err) != exitcode.Auth {
		t.Fatalf("refresh: %v", err)
	}
	if _, err := client.DeviceLogin(context.Background(), DeviceFlowSettings{Scope: "x", Out: io.Discard}); exitcode.CodeOf(err) != "invalid_client" || exitcode.From(err) != exitcode.Auth {
		t.Fatalf("device: %v", err)
	}
}

func TestPKCEMatchesTheSpecVector(t *testing.T) {
	if got := Challenge("dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk"); got != "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM" {
		t.Fatalf("challenge %q", got)
	}
	verifier, challenge, err := NewPKCE()
	if err != nil || len(verifier) < 43 || Challenge(verifier) != challenge {
		t.Fatalf("pkce %q %q %v", verifier, challenge, err)
	}
}

func browserVisiting(t *testing.T, fake *fakeServer, mutate func(query url.Values), captured *url.Values) func(string) error {
	return func(target string) error {
		parsed, _ := url.Parse(target)
		query := parsed.Query()
		*captured = query
		fake.mu.Lock()
		fake.challenge = query.Get("code_challenge")
		fake.mu.Unlock()
		callback, _ := url.Parse(query.Get("redirect_uri"))
		answer := url.Values{"code": {"the-code"}, "state": {query.Get("state")}}
		if mutate != nil {
			mutate(answer)
		}
		callback.RawQuery = answer.Encode()
		go func() {
			reply, err := http.Get(callback.String())
			if err == nil {
				reply.Body.Close()
			}
		}()
		return nil
	}
}

func TestLoopbackLoginSendsExactRequestAndExchangesWithVerifier(t *testing.T) {
	fake := newFakeServer(t)
	client, _ := fake.client(t)
	var query url.Values
	var out strings.Builder
	tokens, err := client.LoopbackLogin(context.Background(), LoopbackOptions{
		Scope: "projects.read files.read", Open: browserVisiting(t, fake, nil, &query), Out: &out, Timeout: 5 * time.Second,
	})
	if err != nil || tokens.AccessToken == "" {
		t.Fatalf("login: %+v %v", tokens, err)
	}
	redirect, _ := url.Parse(query.Get("redirect_uri"))
	if redirect.Scheme != "http" || redirect.Hostname() != "127.0.0.1" || redirect.Port() == "" || redirect.Path != "/callback" || redirect.RawQuery != "" {
		t.Fatalf("redirect %q", redirect)
	}
	if query.Get("response_type") != "code" || query.Get("client_id") != "reelbolt-cli" || query.Get("code_challenge_method") != "S256" || query.Get("scope") != "projects.read files.read" || query.Get("state") == "" {
		t.Fatalf("authorize query %v", query)
	}
	if strings.Contains(out.String(), tokens.AccessToken) || strings.Contains(out.String(), tokens.RefreshToken) {
		t.Fatalf("token printed: %q", out.String())
	}
}

func TestLoopbackRefusesStateMismatchWithoutExchange(t *testing.T) {
	fake := newFakeServer(t)
	client, _ := fake.client(t)
	var query url.Values
	_, err := client.LoopbackLogin(context.Background(), LoopbackOptions{
		Scope: "x", Open: browserVisiting(t, fake, func(answer url.Values) { answer.Set("state", "forged") }, &query), Out: io.Discard, Timeout: 500 * time.Millisecond,
	})
	if exitcode.CodeOf(err) != "login_timeout" {
		t.Fatalf("got %v", err)
	}
	if fake.issued != 0 {
		t.Fatal("a token was issued after a state mismatch")
	}
}

func TestLoopbackTimesOut(t *testing.T) {
	fake := newFakeServer(t)
	client, _ := fake.client(t)
	_, err := client.LoopbackLogin(context.Background(), LoopbackOptions{Scope: "x", Open: func(string) error { return nil }, Out: io.Discard, Timeout: 100 * time.Millisecond})
	if exitcode.CodeOf(err) != "login_timeout" {
		t.Fatalf("got %v", err)
	}
}

func TestLoopbackIgnoresOtherPathsAndAcceptsPastedCallback(t *testing.T) {
	fake := newFakeServer(t)
	client, _ := fake.client(t)
	var out safeBuffer
	reader, writer := io.Pipe()
	go func() {
		for {
			if text := out.String(); strings.Contains(text, "http://") {
				break
			}
			time.Sleep(10 * time.Millisecond)
		}
		address := strings.Fields(strings.SplitN(out.String(), "\n\n", 3)[1])[0]
		parsed, _ := url.Parse(address)
		query := parsed.Query()
		fake.mu.Lock()
		fake.challenge = query.Get("code_challenge")
		fake.mu.Unlock()
		redirect, _ := url.Parse(query.Get("redirect_uri"))
		other := *redirect
		other.Path = "/other"
		if reply, err := http.Get(other.String() + "?code=the-code&state=" + query.Get("state")); err == nil {
			if reply.StatusCode != http.StatusNotFound {
				t.Errorf("other path answered %d", reply.StatusCode)
			}
			reply.Body.Close()
		}
		_, _ = io.WriteString(writer, redirect.String()+"?code=the-code&state="+url.QueryEscape(query.Get("state"))+"\n")
	}()
	tokens, err := client.LoopbackLogin(context.Background(), LoopbackOptions{Scope: "x", NoBrowser: true, Stdin: reader, Out: &out, Timeout: 5 * time.Second})
	if err != nil || tokens.AccessToken == "" {
		t.Fatalf("paste login: %+v %v", tokens, err)
	}
}

type safeBuffer struct {
	mu      sync.Mutex
	builder strings.Builder
}

func (b *safeBuffer) Write(p []byte) (int, error) {
	b.mu.Lock()
	defer b.mu.Unlock()
	return b.builder.Write(p)
}

func (b *safeBuffer) String() string {
	b.mu.Lock()
	defer b.mu.Unlock()
	return b.builder.String()
}

func TestDevicePollingHonoursIntervalAndSlowDown(t *testing.T) {
	fake := newFakeServer(t)
	fake.deviceReplies = []string{"authorization_pending", "slow_down", "authorization_pending", "ok"}
	client, _ := fake.client(t)
	var sleeps []time.Duration
	client.Sleep = func(_ context.Context, d time.Duration) error { sleeps = append(sleeps, d); return nil }
	var out strings.Builder
	tokens, err := client.DeviceLogin(context.Background(), DeviceFlowSettings{Scope: "x", Out: &out})
	if err != nil || tokens.AccessToken == "" {
		t.Fatalf("device: %v", err)
	}
	want := []time.Duration{5 * time.Second, 5 * time.Second, 10 * time.Second, 10 * time.Second}
	if len(sleeps) != len(want) {
		t.Fatalf("sleeps %v", sleeps)
	}
	for i := range want {
		if sleeps[i] != want[i] {
			t.Fatalf("sleeps %v want %v", sleeps, want)
		}
	}
	if !strings.Contains(out.String(), "ABCD-1234") || !strings.Contains(out.String(), "verify.example") || strings.Contains(out.String(), "dev-secret") {
		t.Fatalf("device output %q", out.String())
	}
}

func TestDeviceFailuresMapToNamedCodes(t *testing.T) {
	cases := map[string]string{"access_denied": "access_denied", "expired_token": "device_code_expired"}
	for reply, code := range cases {
		fake := newFakeServer(t)
		fake.deviceReplies = []string{reply}
		client, _ := fake.client(t)
		_, err := client.DeviceLogin(context.Background(), DeviceFlowSettings{Scope: "x", Out: io.Discard})
		if exitcode.CodeOf(err) != code || exitcode.From(err) != exitcode.Auth {
			t.Fatalf("%s: got %v", reply, err)
		}
	}
}

func TestDeviceStopsWhenTheCodeExpiresLocally(t *testing.T) {
	fake := newFakeServer(t)
	client, _ := fake.client(t)
	_, err := client.DeviceLogin(context.Background(), DeviceFlowSettings{Scope: "x", Out: io.Discard})
	if exitcode.CodeOf(err) != "device_code_expired" {
		t.Fatalf("got %v", err)
	}
	if fake.deviceCalls != 120 {
		t.Fatalf("polled %d times", fake.deviceCalls)
	}
}

func newSession(t *testing.T, fake *fakeServer, dir string, now time.Time) *Session {
	t.Helper()
	client, _ := fake.client(t)
	server, _ := url.Parse(fake.URL)
	return &Session{
		Store:  credstore.New(credstore.Options{Dir: dir, NoKeyring: true}),
		Client: client,
		Origin: credstore.Origin(server),
		Getenv: func(string) string { return "" },
		Now:    func() time.Time { return now },
	}
}

func seed(t *testing.T, session *Session, access, refresh string, expires time.Time) {
	t.Helper()
	_, err := session.Store.Save(credstore.Record{Server: session.Origin, Method: credstore.MethodOAuth, AccessToken: access, RefreshToken: refresh, Scope: "projects.read", ExpiresAt: expires})
	if err != nil {
		t.Fatal(err)
	}
}

func TestTokenReturnsFreshTokenWithoutNetworkAndEnvKeyWins(t *testing.T) {
	fake := newFakeServer(t)
	now := time.Now()
	session := newSession(t, fake, filepath.Join(t.TempDir(), "c"), now)
	seed(t, session, "stored-access", "r1", now.Add(time.Hour))
	token, err := session.Token(context.Background())
	if err != nil || token != "stored-access" || fake.refreshCalls != 0 {
		t.Fatalf("token %q %v calls %d", token, err, fake.refreshCalls)
	}
	session.Getenv = func(name string) string {
		if name == APIKeyEnv {
			return "rbk_envkey"
		}
		return ""
	}
	if token, _ := session.Token(context.Background()); token != "rbk_envkey" {
		t.Fatalf("env key lost: %q", token)
	}
}

func TestRefreshRotatesAndPersistsTheNewRefreshToken(t *testing.T) {
	fake := newFakeServer(t)
	fake.refreshValid = "r1"
	now := time.Now()
	session := newSession(t, fake, filepath.Join(t.TempDir(), "c"), now)
	seed(t, session, "old", "r1", now.Add(-time.Minute))
	token, err := session.Token(context.Background())
	if err != nil || token == "old" || token == "" {
		t.Fatalf("token %q %v", token, err)
	}
	stored, _, _ := session.Store.Load(session.Origin)
	if stored.RefreshToken == "r1" || stored.RefreshToken != fake.refreshValid || stored.AccessToken != token {
		t.Fatalf("rotation not persisted: %+v", stored)
	}
}

func TestConcurrentProcessesSpendTheRefreshTokenOnce(t *testing.T) {
	fake := newFakeServer(t)
	fake.refreshValid = "r1"
	now := time.Now()
	dir := filepath.Join(t.TempDir(), "c")
	seed(t, newSession(t, fake, dir, now), "old", "r1", now.Add(-time.Minute))
	var wg sync.WaitGroup
	errs := make(chan error, 8)
	tokens := make(chan string, 8)
	for i := 0; i < 8; i++ {
		wg.Add(1)
		go func() {
			defer wg.Done()
			token, err := newSession(t, fake, dir, now).Token(context.Background())
			errs <- err
			tokens <- token
		}()
	}
	wg.Wait()
	close(errs)
	close(tokens)
	for err := range errs {
		if err != nil {
			t.Fatalf("concurrent refresh failed: %v", err)
		}
	}
	seen := map[string]bool{}
	for token := range tokens {
		seen[token] = true
	}
	if fake.refreshCalls != 1 || len(seen) != 1 {
		t.Fatalf("refresh calls %d distinct tokens %d", fake.refreshCalls, len(seen))
	}
}

func TestInvalidGrantAsksForLoginAndDoesNotLoop(t *testing.T) {
	fake := newFakeServer(t)
	fake.refreshValid = "different"
	now := time.Now()
	session := newSession(t, fake, filepath.Join(t.TempDir(), "c"), now)
	seed(t, session, "old", "r1", now.Add(-time.Minute))
	_, err := session.Token(context.Background())
	if exitcode.CodeOf(err) != "login_required" || exitcode.From(err) != exitcode.Auth {
		t.Fatalf("got %v", err)
	}
	if fake.refreshCalls != 1 {
		t.Fatalf("refresh attempted %d times", fake.refreshCalls)
	}
	if _, err := session.Token(context.Background()); exitcode.CodeOf(err) != "not_signed_in" || fake.refreshCalls != 1 {
		t.Fatalf("second call: %v calls %d", err, fake.refreshCalls)
	}
}

func TestLogoutRevokesAndReportsFailureButRemovesLocalRecord(t *testing.T) {
	fake := newFakeServer(t)
	now := time.Now()
	session := newSession(t, fake, filepath.Join(t.TempDir(), "c"), now)
	seed(t, session, "a", "r1", now.Add(time.Hour))
	result, err := session.Logout(context.Background())
	if err != nil || !result.Revoked || result.ServerGrantMayRemain || len(fake.revoked) != 1 || fake.revoked[0] != "r1" {
		t.Fatalf("logout %+v %v revoked %v", result, err, fake.revoked)
	}
	seed(t, session, "a", "r2", now.Add(time.Hour))
	fake.revokeStatus = http.StatusInternalServerError
	result, err = session.Logout(context.Background())
	if err != nil || result.Revoked || !result.ServerGrantMayRemain || result.RevokeError == nil {
		t.Fatalf("failed revoke %+v %v", result, err)
	}
	if _, _, err := session.Store.Load(session.Origin); err == nil {
		t.Fatal("local record survived logout")
	}
}

func TestInstallRevokesThePreviousGrantAfterSavingTheNewOne(t *testing.T) {
	fake := newFakeServer(t)
	now := time.Now()
	session := newSession(t, fake, filepath.Join(t.TempDir(), "c"), now)
	seed(t, session, "a", "old-refresh", now.Add(time.Hour))
	result, err := session.Install(context.Background(), RecordFromTokens(session.Origin, Tokens{AccessToken: "new", RefreshToken: "new-r", ExpiresIn: 3600}, now))
	if err != nil || !result.Replaced || result.RevokeFailed != nil || fake.revoked[0] != "old-refresh" {
		t.Fatalf("install %+v %v %v", result, err, fake.revoked)
	}
	stored, _, _ := session.Store.Load(session.Origin)
	if stored.AccessToken != "new" {
		t.Fatalf("stored %+v", stored)
	}
}

func TestDefaultScopesExcludeWebhookAdministration(t *testing.T) {
	for _, scope := range DefaultScopes {
		if scope == "webhooks.manage" {
			t.Fatalf("DefaultScopes must not request %s", scope)
		}
	}
}

func TestTokenEndpointRedirectIsNamedAndSaysWhere(t *testing.T) {
	redirecting := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		w.Header().Set("Location", "https://login.example/elsewhere")
		w.WriteHeader(http.StatusMovedPermanently)
	}))
	defer redirecting.Close()
	server, _ := url.Parse(redirecting.URL)
	client := &Client{Server: server, HTTP: &http.Client{CheckRedirect: func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse }}}
	if _, err := client.Refresh(context.Background(), "r"); exitcode.CodeOf(err) != "server_redirected" || exitcode.From(err) != exitcode.Network || !strings.Contains(err.Error(), "login.example/elsewhere") {
		t.Fatalf("redirect: %v", err)
	}
}

func TestDevicePollingSurvivesTransientTokenFailures(t *testing.T) {
	var calls int
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		switch r.URL.Path {
		case "/api/public/v1/oauth/device/code":
			writeJSON(w, http.StatusOK, map[string]any{
				"device_code": "dev-secret", "user_code": "ABCD-1234", "verification_uri": "https://verify.example/device",
				"verification_uri_complete": "https://verify.example/device?c=ABCD-1234", "expires_in": 600, "interval": 1,
			})
		case "/api/public/v1/oauth/token":
			calls++
			switch calls {
			case 1:
				w.WriteHeader(http.StatusServiceUnavailable)
			case 2:
				w.WriteHeader(http.StatusTooManyRequests)
			default:
				writeJSON(w, http.StatusOK, map[string]any{"access_token": "a1", "token_type": "Bearer", "expires_in": 3600, "refresh_token": "r1", "scope": "projects.read"})
			}
		}
	}))
	defer server.Close()
	parsed, _ := url.Parse(server.URL)
	client := &Client{Server: parsed, HTTP: server.Client(), Sleep: func(context.Context, time.Duration) error { return nil }}
	var out strings.Builder
	tokens, err := client.DeviceLogin(context.Background(), DeviceFlowSettings{Scope: "x", Out: &out})
	if err != nil || tokens.AccessToken != "a1" {
		t.Fatalf("device: %v token %q", err, tokens.AccessToken)
	}
	if calls != 3 {
		t.Fatalf("polled %d times, want 3", calls)
	}
}

func TestLoopbackAlwaysPrintsTheAuthorizeAddress(t *testing.T) {
	fake := newFakeServer(t)
	client, _ := fake.client(t)
	var out strings.Builder
	tokens, err := client.LoopbackLogin(context.Background(), LoopbackOptions{
		Scope: "x", Open: func(string) error { return nil }, Out: &out, Timeout: 100 * time.Millisecond,
	})
	if err == nil || exitcode.CodeOf(err) != "login_timeout" {
		t.Fatalf("expected a timeout, got token %q err %v", tokens.AccessToken, err)
	}
	if !strings.Contains(out.String(), "/api/public/v1/oauth/authorize") {
		t.Fatalf("the authorize address was not printed: %q", out.String())
	}
}

func TestDevicePollingStopsAtATokenRedirect(t *testing.T) {
	var calls int
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		switch r.URL.Path {
		case "/api/public/v1/oauth/device/code":
			writeJSON(w, http.StatusOK, map[string]any{
				"device_code": "dev-secret", "user_code": "ABCD-1234", "verification_uri": "https://verify.example/device",
				"verification_uri_complete": "https://verify.example/device?c=ABCD-1234", "expires_in": 600, "interval": 1,
			})
		case "/api/public/v1/oauth/token":
			calls++
			w.Header().Set("Location", "https://login.example/elsewhere")
			w.WriteHeader(http.StatusMovedPermanently)
		}
	}))
	defer server.Close()
	parsed, _ := url.Parse(server.URL)
	client := &Client{
		Server: parsed,
		HTTP:   &http.Client{CheckRedirect: func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse }},
		Sleep:  func(context.Context, time.Duration) error { return nil },
	}
	var out strings.Builder
	if _, err := client.DeviceLogin(context.Background(), DeviceFlowSettings{Scope: "x", Out: &out}); exitcode.CodeOf(err) != "server_redirected" {
		t.Fatalf("a redirect must stop the poll at once: %v", err)
	}
	if calls != 1 {
		t.Fatalf("a redirect must not be retried; polled %d times", calls)
	}
}

func TestDevicePollingIsBoundedWhenTheServerOmitsExpiry(t *testing.T) {
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		switch r.URL.Path {
		case "/api/public/v1/oauth/device/code":
			writeJSON(w, http.StatusOK, map[string]any{
				"device_code": "dev-secret", "user_code": "ABCD-1234", "verification_uri": "https://verify.example/device",
				"verification_uri_complete": "https://verify.example/device?c=ABCD-1234", "interval": 1,
			})
		case "/api/public/v1/oauth/token":
			w.WriteHeader(http.StatusServiceUnavailable)
		}
	}))
	defer server.Close()
	parsed, _ := url.Parse(server.URL)
	client := &Client{
		Server: parsed, HTTP: server.Client(),
		Sleep:        func(context.Context, time.Duration) error { return nil },
		DeviceExpiry: 2 * time.Second,
	}
	var out strings.Builder
	if _, err := client.DeviceLogin(context.Background(), DeviceFlowSettings{Scope: "x", Out: &out}); exitcode.CodeOf(err) != "device_code_expired" {
		t.Fatalf("a poll without an expiry must stop at the default bound: %v", err)
	}
}
