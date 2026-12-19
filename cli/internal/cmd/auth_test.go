package cmd

import (
	"bytes"
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"net/url"
	"path/filepath"
	"strings"
	"sync"
	"testing"
	"time"

	"github.com/ReelBolt/reelbolt/cli/internal/credstore"
	"github.com/ReelBolt/reelbolt/cli/internal/exitcode"
	"github.com/ReelBolt/reelbolt/cli/internal/oauth"
)

func seedOAuthCredential(t *testing.T, dir, origin, access, refresh string) {
	t.Helper()
	store := credstore.New(credstore.Options{Dir: dir, NoKeyring: true})
	record := oauth.RecordFromTokens(origin, oauth.Tokens{AccessToken: access, RefreshToken: refresh, ExpiresIn: 3600}, time.Now())
	if _, err := store.Save(record); err != nil {
		t.Fatal(err)
	}
}

var (
	issuedAccess  = strings.Join([]string{"rbo", "access", "fixture", "1"}, "_")
	issuedRefresh = strings.Join([]string{"rbo", "refresh", "fixture", "1"}, "_")
	pastedAPIKey  = strings.Join([]string{"rbk", "apikey", "fixture", "2"}, "_")
)

type authServer struct {
	*httptest.Server
	mu      sync.Mutex
	revoked []string
	meAuth  []string

	revokeStatus int
	expiresIn    int
	tokenFails   bool
	tokenCalls   int
}

func newAuthServer(t *testing.T) *authServer {
	t.Helper()
	fake := &authServer{expiresIn: 3600}
	mux := http.NewServeMux()
	mux.HandleFunc("/api/public/v1/oauth/device/code", func(w http.ResponseWriter, r *http.Request) {
		_ = json.NewEncoder(w).Encode(map[string]any{
			"device_code": "dev-SECRET", "user_code": "WXYZ-9876", "verification_uri": "https://verify.example/device", "expires_in": 600, "interval": 0,
		})
	})
	mux.HandleFunc("/api/public/v1/oauth/token", func(w http.ResponseWriter, r *http.Request) {
		fake.mu.Lock()
		fake.tokenCalls++
		failing, expires := fake.tokenFails, fake.expiresIn
		fake.mu.Unlock()
		if failing {
			w.WriteHeader(http.StatusInternalServerError)
			return
		}
		_ = json.NewEncoder(w).Encode(map[string]any{
			"access_token": issuedAccess, "token_type": "Bearer", "expires_in": expires, "refresh_token": issuedRefresh, "scope": "projects.read runs.read",
		})
	})
	mux.HandleFunc("/api/public/v1/oauth/revoke", func(w http.ResponseWriter, r *http.Request) {
		_ = r.ParseForm()
		fake.mu.Lock()
		fake.revoked = append(fake.revoked, r.PostForm.Get("token"))
		status := fake.revokeStatus
		fake.mu.Unlock()
		if status != 0 {
			w.WriteHeader(status)
		}
	})
	mux.HandleFunc("/api/public/v1/me", func(w http.ResponseWriter, r *http.Request) {
		fake.mu.Lock()
		fake.meAuth = append(fake.meAuth, r.Header.Get("Authorization"))
		fake.mu.Unlock()
		switch r.Header.Get("Authorization") {
		case "Bearer " + issuedAccess:
			_ = json.NewEncoder(w).Encode(map[string]any{
				"user": map[string]string{"email": "dev@example.com"}, "organization": map[string]string{"name": "Acme"},
				"scopes": []string{"projects.read", "runs.read"}, "expiresAt": "2030-01-01T00:00:00Z", "actingAs": map[string]string{"type": "oauth"},
			})
		case "Bearer " + pastedAPIKey:
			_ = json.NewEncoder(w).Encode(map[string]any{
				"key": map[string]any{"name": "ci", "scopes": []string{"files.read"}}, "organization": map[string]string{"name": "Acme"},
				"actingAs": map[string]string{"type": "apiKey", "name": "ci"},
			})
		default:
			w.WriteHeader(http.StatusUnauthorized)
			_, _ = w.Write([]byte(`{"error":{"code":"api_key_required","message":"nope"}}`))
		}
	})
	mux.HandleFunc("/api/public/v1/openapi.json", func(w http.ResponseWriter, r *http.Request) {
		_, _ = w.Write([]byte(`{"info":{"version":"1.2.3"}}`))
	})
	fake.Server = httptest.NewServer(mux)
	t.Cleanup(fake.Close)
	return fake
}

func authEnv(t *testing.T, fake *authServer) map[string]string {
	return map[string]string{
		"REELBOLT_URL":        fake.URL,
		"REELBOLT_NO_KEYRING": "1",
		"REELBOLT_CONFIG_DIR": filepath.Join(t.TempDir(), "cfg"),
	}
}

func runWithStdin(env map[string]string, stdin string, args ...string) result {
	var stdout, stderr bytes.Buffer
	code := Execute(args, Env{Stdout: &stdout, Stderr: &stderr, Stdin: strings.NewReader(stdin), Getenv: func(name string) string { return env[name] }})
	return result{code, stdout.String(), stderr.String()}
}

func assertNoSecrets(t *testing.T, outputs ...result) {
	t.Helper()
	for _, out := range outputs {
		for _, secret := range []string{issuedAccess, issuedRefresh, pastedAPIKey, "dev-SECRET"} {
			if strings.Contains(out.stdout, secret) || strings.Contains(out.stderr, secret) {
				t.Fatalf("secret %q leaked: stdout %q stderr %q", secret, out.stdout, out.stderr)
			}
		}
	}
}

func TestDeviceLoginStatusDoctorLogoutLifecycle(t *testing.T) {
	fake := newAuthServer(t)
	env := authEnv(t, fake)

	login := runWithStdin(env, "", "auth", "login", "--device")
	if login.code != 0 || !strings.Contains(login.stdout, "stored in:") || !strings.Contains(login.stdout, "projects.read runs.read") || !strings.Contains(login.stdout, "method: oauth") {
		t.Fatalf("login %+v", login)
	}
	if !strings.Contains(login.stderr, "WXYZ-9876") || !strings.Contains(login.stderr, "verify.example") {
		t.Fatalf("device prompt missing: %q", login.stderr)
	}
	status := runWithStdin(env, "", "auth", "status", "--json")
	var envelope struct {
		Result StatusResult `json:"result"`
	}
	if err := json.Unmarshal([]byte(status.stdout), &envelope); err != nil || status.code != 0 || envelope.Result.Identity != "dev@example.com" || envelope.Result.ExpiresAt == "" || len(envelope.Result.Scopes) != 2 {
		t.Fatalf("status %+v err %v", status, err)
	}
	doctor := runWithStdin(env, "", "doctor", "--json")
	var report struct {
		Result DoctorReport `json:"result"`
	}
	if err := json.Unmarshal([]byte(doctor.stdout), &report); err != nil || !report.Result.SignedIn || len(report.Result.Scopes) != 2 {
		t.Fatalf("doctor %+v err %v", doctor, err)
	}
	logout := runWithStdin(env, "", "auth", "logout")
	if logout.code != 0 || !strings.Contains(logout.stdout, "revoked") || len(fake.revoked) != 1 || fake.revoked[0] != issuedRefresh {
		t.Fatalf("logout %+v revoked %v", logout, fake.revoked)
	}
	after := runWithStdin(env, "", "auth", "status")
	if after.code != exitcode.Auth || !strings.Contains(after.stderr, "not_signed_in") {
		t.Fatalf("after logout %+v", after)
	}
	assertNoSecrets(t, login, status, doctor, logout, after)
}

func TestAPIKeyLoginFromStdinAndEnvPrecedence(t *testing.T) {
	fake := newAuthServer(t)
	env := authEnv(t, fake)
	login := runWithStdin(env, pastedAPIKey+"\n", "auth", "login", "--api-key", "--token-stdin")
	if login.code != 0 || !strings.Contains(login.stdout, "method: apikey") {
		t.Fatalf("login %+v", login)
	}
	status := runWithStdin(env, "", "auth", "status")
	if status.code != 0 || !strings.Contains(status.stdout, "identity: ci") {
		t.Fatalf("status %+v", status)
	}
	env["REELBOLT_API_KEY"] = issuedAccess
	envStatus := runWithStdin(env, "", "auth", "status")
	if !strings.Contains(envStatus.stdout, "dev@example.com") || !strings.Contains(envStatus.stdout, "source: env REELBOLT_API_KEY") {
		t.Fatalf("env key did not win: %+v", envStatus)
	}
	delete(env, "REELBOLT_API_KEY")
	logout := runWithStdin(env, "", "auth", "logout")
	if logout.code != 0 || len(fake.revoked) != 0 || !strings.Contains(logout.stdout, "stays valid") {
		t.Fatalf("logout %+v revoked %v", logout, fake.revoked)
	}
	assertNoSecrets(t, login, status, envStatus, logout)
}

func TestAPIKeyIsRejectedWhenTheServerRefusesIt(t *testing.T) {
	fake := newAuthServer(t)
	env := authEnv(t, fake)
	login := runWithStdin(env, "rbk_bad\n", "auth", "login", "--api-key", "--token-stdin")
	if login.code != exitcode.Auth {
		t.Fatalf("login %+v", login)
	}
	if status := runWithStdin(env, "", "auth", "status"); status.code != exitcode.Auth {
		t.Fatalf("a refused key was stored: %+v", status)
	}
}

func TestLoginUsageErrors(t *testing.T) {
	fake := newAuthServer(t)
	env := authEnv(t, fake)
	for _, args := range [][]string{
		{"auth", "login", "--device", "--no-browser"},
		{"auth", "login", "--token-stdin"},
		{"auth", "login", "--api-key"},
	} {
		if got := runWithStdin(env, "", args...); got.code != exitcode.Usage {
			t.Fatalf("%v: exit %d stderr %q", args, got.code, got.stderr)
		}
	}
}

func TestTwoServersNeverShareACredential(t *testing.T) {
	first, second := newAuthServer(t), newAuthServer(t)
	env := authEnv(t, first)
	if login := runWithStdin(env, "", "auth", "login", "--device"); login.code != 0 {
		t.Fatalf("login %+v", login)
	}
	env["REELBOLT_URL"] = second.URL
	if status := runWithStdin(env, "", "auth", "status"); status.code != exitcode.Auth {
		t.Fatalf("second server saw the first server's credential: %+v", status)
	}
	if _, err := url.Parse(second.URL); err != nil || len(second.meAuth) != 0 {
		t.Fatalf("token sent to the wrong server: %v", second.meAuth)
	}
}

func expiredCredentialWithBrokenRefresh(t *testing.T) (*authServer, map[string]string) {
	t.Helper()
	fake := newAuthServer(t)
	env := authEnv(t, fake)
	fake.expiresIn = 0
	if login := runWithStdin(env, "", "auth", "login", "--device"); login.code != 0 {
		t.Fatalf("login %+v", login)
	}
	fake.tokenFails = true
	fake.tokenCalls = 0
	return fake, env
}

func TestLogoutAndLoginDoNotNeedARefreshableCredential(t *testing.T) {
	fake, env := expiredCredentialWithBrokenRefresh(t)
	login := runWithStdin(env, pastedAPIKey+"\n", "auth", "login", "--api-key", "--token-stdin")
	if login.code != 0 || fake.tokenCalls != 0 {
		t.Fatalf("api-key login %+v token calls %d", login, fake.tokenCalls)
	}
	fake2, env2 := expiredCredentialWithBrokenRefresh(t)
	logout := runWithStdin(env2, "", "auth", "logout")
	if logout.code != 0 || fake2.tokenCalls != 0 {
		t.Fatalf("logout %+v token calls %d", logout, fake2.tokenCalls)
	}
	if after := runWithStdin(env2, "", "auth", "status"); !strings.Contains(after.stderr, "not_signed_in") {
		t.Fatalf("local record survived: %+v", after)
	}
}

func TestPublicCommandsAndDryRunNeverRefresh(t *testing.T) {
	fake, env := expiredCredentialWithBrokenRefresh(t)
	for _, args := range [][]string{{"api", "list"}, {"schema", "x"}, {"--dry-run", "api", "call", "x"}, {"search", "x"}} {
		runWithStdin(env, "", args...)
	}
	if fake.tokenCalls != 0 {
		t.Fatalf("a command that needs no credential called the token endpoint %d times", fake.tokenCalls)
	}
}

func TestFailedRevokeIsNeverSilentUnderQuiet(t *testing.T) {
	fake := newAuthServer(t)
	env := authEnv(t, fake)
	runWithStdin(env, "", "auth", "login", "--device")
	fake.revokeStatus = http.StatusInternalServerError
	logout := runWithStdin(env, "", "--quiet", "auth", "logout")
	if logout.code != 0 || logout.stdout != "" || !strings.Contains(logout.stderr, "revoking the grant on the server failed") {
		t.Fatalf("logout %+v", logout)
	}
}

func TestRejectedTokenIsRefreshedOnceThenRetried(t *testing.T) {
	server := newVerbServer(t)
	server.respond = func(r *http.Request, _ []byte) (int, string) {
		switch r.URL.Path {
		case "/api/public/v1/oauth/token":
			return 200, `{"access_token":"fresh-token","token_type":"Bearer","expires_in":3600,"refresh_token":"rotated-refresh","scope":"projects.read"}`
		case "/api/public/v1/me":
			if r.Header.Get("Authorization") == "Bearer fresh-token" {
				return 200, `{"scopes":["projects.read"]}`
			}
			return 401, `{"error":{"code":"unauthorized","message":"denied"}}`
		default:
			return 200, `{"items":[]}`
		}
	}
	dir := filepath.Join(t.TempDir(), "cfg")
	origin, _ := url.Parse(server.URL)
	seedOAuthCredential(t, dir, credstore.Origin(origin), "stale-token", "good-refresh")
	env := map[string]string{"REELBOLT_URL": server.URL, "REELBOLT_NO_KEYRING": "1", "REELBOLT_CONFIG_DIR": dir}
	got := runWithStdin(env, "", "me", "get")
	if got.code != 0 {
		t.Fatalf("exit %d stderr %q", got.code, got.stderr)
	}
	meAuth := []string{}
	tokenCalls := 0
	for _, request := range server.requests {
		switch request.path {
		case "/api/public/v1/me":
			meAuth = append(meAuth, request.header.Get("Authorization"))
		case "/api/public/v1/oauth/token":
			tokenCalls++
		}
	}
	if len(meAuth) != 2 || tokenCalls != 1 {
		t.Fatalf("me calls %d token calls %d", len(meAuth), tokenCalls)
	}
	if meAuth[0] != "Bearer stale-token" || meAuth[1] != "Bearer fresh-token" {
		t.Fatalf("the rejected token was not retried with the refreshed one: %q", meAuth)
	}
}

func TestRejectedTokenWithDeadRefreshAsksForLogin(t *testing.T) {
	server := newVerbServer(t)
	server.respond = func(r *http.Request, _ []byte) (int, string) {
		if r.URL.Path == "/api/public/v1/oauth/token" {
			return 400, `{"error":"invalid_grant"}`
		}
		return 401, `{"error":{"code":"unauthorized","message":"denied"}}`
	}
	dir := filepath.Join(t.TempDir(), "cfg")
	origin, _ := url.Parse(server.URL)
	seedOAuthCredential(t, dir, credstore.Origin(origin), "stale-token", "dead-refresh")
	env := map[string]string{"REELBOLT_URL": server.URL, "REELBOLT_NO_KEYRING": "1", "REELBOLT_CONFIG_DIR": dir}
	got := runWithStdin(env, "", "me", "get")
	if got.code != exitcode.Auth || !strings.Contains(got.stderr, "login_required") {
		t.Fatalf("exit %d stderr %q", got.code, got.stderr)
	}
}

func TestEnvKeyIsNeverRefreshedBackToStoredOAuth(t *testing.T) {
	server := newVerbServer(t)
	server.respond = func(r *http.Request, _ []byte) (int, string) {
		switch r.URL.Path {
		case "/api/public/v1/oauth/token":
			return 200, `{"access_token":"fresh-token","token_type":"Bearer","expires_in":3600,"refresh_token":"rotated-refresh","scope":"projects.read"}`
		default:
			return 401, `{"error":{"code":"unauthorized","message":"denied"}}`
		}
	}
	dir := filepath.Join(t.TempDir(), "cfg")
	origin, _ := url.Parse(server.URL)
	seedOAuthCredential(t, dir, credstore.Origin(origin), "stale-token", "good-refresh")
	env := map[string]string{
		"REELBOLT_URL":        server.URL,
		"REELBOLT_NO_KEYRING": "1",
		"REELBOLT_CONFIG_DIR": dir,
		"REELBOLT_API_KEY":    "rbk_envkey",
	}
	got := runWithStdin(env, "", "me", "get")
	if got.code != exitcode.Auth {
		t.Fatalf("exit %d stderr %q", got.code, got.stderr)
	}
	tokenCalls := 0
	for _, request := range server.requests {
		if request.path == "/api/public/v1/oauth/token" {
			tokenCalls++
		}
	}
	if tokenCalls != 0 {
		t.Fatalf("an env key must never fall back to the stored sign-in: %d refresh calls", tokenCalls)
	}
}
