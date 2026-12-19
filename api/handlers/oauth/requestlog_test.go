package oauth

import (
	"bytes"
	"context"
	"log"
	"net/http"
	"net/http/httptest"
	"net/url"
	"os"
	"strings"
	"testing"

	"github.com/gorilla/mux"
)

func captureLog(t *testing.T) *bytes.Buffer {
	t.Helper()
	var buf bytes.Buffer
	log.SetOutput(&buf)
	t.Cleanup(func() { log.SetOutput(os.Stderr) })
	return &buf
}

func TestRequestLogOneLinePerRequestWithoutSecrets(t *testing.T) {
	newHarness(t)
	router := mux.NewRouter()
	router.Use(RequestLog)
	RegisterRoutes(router)
	authorize := router.PathPrefix("").Subrouter()
	authorize.Use(AuthorizeAuthMiddleware())
	RegisterAuthorizeRoutes(authorize)

	const query = "?code=CANARY_code&state=CANARY_state&redirect_uri=https://CANARY_redirect.test"
	form := func(grant string) string {
		return url.Values{
			"grant_type": {grant}, "code": {"CANARY_code"}, "client_id": {"CANARY_client"},
			"client_secret": {"CANARY_secret"}, "refresh_token": {"CANARY_refresh"},
			"redirect_uri": {"https://CANARY_redirect.test"},
		}.Encode()
	}
	formType, jsonType := "application/x-www-form-urlencoded", "application/json"
	cases := []struct {
		name, method, path, contentType, body string
		grant                                 string
	}{
		{"metadata", "GET", "/.well-known/oauth-authorization-server", "", "", ""},
		{"register", "POST", "/oauth/register", jsonType, `{"client_name":"CANARY_name"`, ""},
		{"register refused by content type", "POST", "/oauth/register", formType, "x=CANARY_body", ""},
		{"token code", "POST", "/oauth/token", formType, form("authorization_code"), "authorization_code"},
		{"token refresh json", "POST", "/oauth/token", jsonType, `{"grant_type":"refresh_token","refresh_token":"CANARY_refresh"}`, "refresh_token"},
		{"token other", "POST", "/oauth/token", formType, form("CANARY_grant"), "other"},
		{"token unreadable", "POST", "/oauth/token", jsonType, `{CANARY_body`, "other"},
		{"revoke", "POST", "/oauth/revoke", formType, "token=CANARY_token", ""},
		{"authorize GET", "GET", "/oauth/authorize", "", "", ""},
		{"authorize POST", "POST", "/oauth/authorize", formType, "consent=CANARY_consent", ""},
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			buf := captureLog(t)
			req := httptest.NewRequestWithContext(context.Background(), tc.method, tc.path+query, strings.NewReader(tc.body))
			if tc.contentType != "" {
				req.Header.Set("Content-Type", tc.contentType)
			}
			req.Header.Set("User-Agent", "probe/1.0")
			req.Header.Set("X-Custom", "CANARY_header")
			req.Header.Set("Cookie", "session=CANARY_cookie")
			router.ServeHTTP(httptest.NewRecorder(), req)

			out := buf.String()
			if strings.Contains(out, "CANARY") {
				t.Fatalf("secret leaked into log: %s", out)
			}
			if n := strings.Count(out, "oauth request:"); n != 1 {
				t.Fatalf("want one request line, got %d: %s", n, out)
			}
			for _, want := range []string{"method=" + tc.method, "path=" + tc.path + " ", "status=", "duration_ms=", `ua="probe/1.0"`} {
				if !strings.Contains(out, want) {
					t.Errorf("missing %q in %s", want, out)
				}
			}
			if tc.grant == "" && strings.Contains(out, "grant_type=") {
				t.Errorf("unexpected grant_type: %s", out)
			}
			if tc.grant != "" && !strings.Contains(out, "grant_type="+tc.grant+"\n") {
				t.Errorf("want grant_type=%s in %s", tc.grant, out)
			}
		})
	}
}

func TestRequestLogRecordsStatusAndLeavesResponseUntouched(t *testing.T) {
	buf := captureLog(t)
	h := RequestLog(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		http.Redirect(w, r, "https://CANARY_location.test", http.StatusFound)
	}))
	rec := httptest.NewRecorder()
	h.ServeHTTP(rec, httptest.NewRequestWithContext(context.Background(), "GET", "/oauth/authorize", nil))
	if rec.Code != http.StatusFound || rec.Header().Get("Location") != "https://CANARY_location.test" {
		t.Fatalf("response changed: %d %v", rec.Code, rec.Header())
	}
	if out := buf.String(); !strings.Contains(out, "status=302") || strings.Contains(out, "CANARY") {
		t.Fatalf("unexpected log: %s", out)
	}
}

func TestRequestLogIgnoresOtherPaths(t *testing.T) {
	for _, path := range []string{"/api/v1/auth/oauth/google", "/oauth/token/extra", "/health"} {
		buf := captureLog(t)
		h := RequestLog(http.HandlerFunc(func(http.ResponseWriter, *http.Request) {}))
		h.ServeHTTP(httptest.NewRecorder(), httptest.NewRequestWithContext(context.Background(), "GET", path, nil))
		if buf.Len() != 0 {
			t.Errorf("%s was logged: %s", path, buf.String())
		}
	}
}

func TestSanitizeUserAgent(t *testing.T) {
	if got := sanitizeUserAgent("a\r\nb\x00c\x1bd\u0085e"); got != "abcde" {
		t.Errorf("control characters not stripped: %q", got)
	}
	if got := sanitizeUserAgent(strings.Repeat("é", 300)); got != strings.Repeat("é", 200) {
		t.Errorf("not truncated to 200 characters: %d", len([]rune(got)))
	}
}
