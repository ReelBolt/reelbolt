package auth

import (
	"context"
	"net/http"
	"net/http/httptest"
	"net/url"
	"strings"
	"testing"

	"github.com/ReelBolt/reelbolt/config"
	"github.com/google/uuid"
	"github.com/gorilla/mux"
)

const testNext = "/api/public/v1/oauth/device?user_code=ABCD-EFGH"

var hostileNexts = []string{
	"//evil.example",
	"///evil.example",
	"/\\evil.example",
	"\\\\evil.example",
	"/app\\..\\evil",
	"https://evil.example",
	"javascript:alert(1)",
	"evil.example",
	"/app login",
	" /app",
	"/app\t",
	"/\t/evil.example",
	"/app\r\nSet-Cookie: x=1",
	"/app\x00",
	"/app\x7f",
	"/app x",
	"/app x",
	"/app\xff",
	"/" + strings.Repeat("a", 2048),
}

func startWithNext(t *testing.T, next string) (state string, stateCookie string, nextCookie *http.Cookie) {
	t.Helper()
	target := "/api/v1/auth/oauth/google/start"
	if next != "" {
		target += "?" + url.Values{"next": {next}}.Encode()
	}
	req := httptest.NewRequestWithContext(context.Background(), "GET", target, nil)
	req = mux.SetURLVars(req, map[string]string{"provider": "google"})
	rec := httptest.NewRecorder()
	handleOAuthStart(rec, req)
	if rec.Code != http.StatusFound {
		t.Fatalf("start: got %d", rec.Code)
	}
	loc, err := url.Parse(rec.Header().Get("Location"))
	if err != nil {
		t.Fatal(err)
	}
	cookies := cookieMap(rec)
	return loc.Query().Get("state"), cookies[oauthStateCookie].Value, cookies[oauthNextCookie]
}

func callbackWithNext(t *testing.T, query url.Values, stateCookie string, nextCookie *http.Cookie) *httptest.ResponseRecorder {
	t.Helper()
	req := httptest.NewRequestWithContext(context.Background(), "GET", "/api/v1/auth/oauth/google/callback?"+query.Encode(), nil)
	req.Header.Set("X-Real-IP", "203.0.113.9")
	req = mux.SetURLVars(req, map[string]string{"provider": "google"})
	req.AddCookie(&http.Cookie{Name: oauthStateCookie, Value: stateCookie})
	if nextCookie != nil {
		req.AddCookie(&http.Cookie{Name: nextCookie.Name, Value: nextCookie.Value})
	}
	rec := httptest.NewRecorder()
	handleOAuthCallback(rec, req)
	return rec
}

func nextFlowSetup(t *testing.T) *harness {
	t.Helper()
	h := oauthSetup(t)
	f := newFakeProvider(t)
	f.userInfo = `{"sub":"123","email":"ada@example.com","email_verified":true,"name":"Ada"}`
	installGoogle(t, f)
	return h
}

func acceptTermsForEveryone(t *testing.T) {
	t.Helper()
	old := sess
	sess.termsVersion = func(_ uuid.UUID) (string, error) { return "1", nil }
	t.Cleanup(func() { sess = old })
}

func assertNextCookieCleared(t *testing.T, rec *httptest.ResponseRecorder) {
	t.Helper()
	c := cookieMap(rec)[oauthNextCookie]
	if c == nil || c.MaxAge >= 0 || c.Value != "" {
		t.Fatalf("next cookie not cleared: %+v", c)
	}
}

func TestOAuthStart_NextIsKeptInAFlowBoundCookie(t *testing.T) {
	nextFlowSetup(t)
	config.Cfg.CookieSecure = true
	state, _, c := startWithNext(t, testNext)
	if c == nil || !c.HttpOnly || !c.Secure || c.SameSite != http.SameSiteLaxMode || c.MaxAge <= 0 || c.MaxAge > 600 {
		t.Fatalf("next cookie: %+v", c)
	}
	if !strings.HasPrefix(c.Value, state+":") || strings.Contains(state, "device") {
		t.Fatalf("cookie %q state %q", c.Value, state)
	}
}

func TestOAuthStart_HostileOrAbsentNextSetsNoCookie(t *testing.T) {
	nextFlowSetup(t)
	for _, next := range append([]string{""}, hostileNexts...) {
		if _, _, c := startWithNext(t, next); c != nil {
			t.Errorf("%q: unexpected cookie %+v", next, c)
		}
	}
}

func TestOAuthCallback_SuccessRedirectsToNext(t *testing.T) {
	nextFlowSetup(t)
	acceptTermsForEveryone(t)
	state, sc, nc := startWithNext(t, testNext)
	rec := callbackWithNext(t, url.Values{"code": {"the-code"}, "state": {state}}, sc, nc)
	if got, want := rec.Header().Get("Location"), config.Cfg.PublicBaseURL+testNext; got != want {
		t.Fatalf("location %q want %q", got, want)
	}
	assertNextCookieCleared(t, rec)
}

func TestOAuthCallback_NoTermsCarriesNextToAcceptTerms(t *testing.T) {
	nextFlowSetup(t)
	state, sc, nc := startWithNext(t, testNext)
	rec := callbackWithNext(t, url.Values{"code": {"the-code"}, "state": {state}}, sc, nc)
	want := config.Cfg.PublicBaseURL + "/app/accept-terms?next=" + url.QueryEscape(testNext)
	if got := rec.Header().Get("Location"); got != want {
		t.Fatalf("location %q want %q", got, want)
	}
	assertNextCookieCleared(t, rec)
}

func TestOAuthCallback_FailureCarriesNextToLogin(t *testing.T) {
	nextFlowSetup(t)
	state, sc, nc := startWithNext(t, testNext)
	rec := callbackWithNext(t, url.Values{"error": {"access_denied"}, "state": {state}}, sc, nc)
	want := config.Cfg.PublicBaseURL + "/app/login?" + url.Values{"error": {"oauth_failed"}, "next": {testNext}}.Encode()
	if got := rec.Header().Get("Location"); got != want {
		t.Fatalf("location %q want %q", got, want)
	}
	assertNextCookieCleared(t, rec)
}

func TestOAuthCallback_NextFromAnotherFlowIsIgnored(t *testing.T) {
	nextFlowSetup(t)
	acceptTermsForEveryone(t)
	_, _, stale := startWithNext(t, testNext)
	state, sc, _ := startWithNext(t, "")
	rec := callbackWithNext(t, url.Values{"code": {"the-code"}, "state": {state}}, sc, stale)
	if got := rec.Header().Get("Location"); got != config.Cfg.PublicBaseURL+"/app/dashboard" {
		t.Fatalf("location %q", got)
	}
	assertNextCookieCleared(t, rec)
}

func TestOAuthCallback_StateMismatchDropsAndClearsNext(t *testing.T) {
	nextFlowSetup(t)
	_, sc, nc := startWithNext(t, testNext)
	rec := callbackWithNext(t, url.Values{"code": {"the-code"}, "state": {"other"}}, sc, nc)
	if got := rec.Header().Get("Location"); got != config.Cfg.PublicBaseURL+"/app/login?error=oauth_failed" {
		t.Fatalf("location %q", got)
	}
	assertNextCookieCleared(t, rec)
}

func TestOAuthCallback_HostileNextInCookieIsRevalidated(t *testing.T) {
	nextFlowSetup(t)
	acceptTermsForEveryone(t)
	for _, next := range hostileNexts {
		state, sc, _ := startWithNext(t, "")
		forged := &http.Cookie{Name: oauthNextCookie, Value: encodeOAuthNextCookie(state, next)}
		rec := callbackWithNext(t, url.Values{"code": {"the-code"}, "state": {state}}, sc, forged)
		if got := rec.Header().Get("Location"); got != config.Cfg.PublicBaseURL+"/app/dashboard" {
			t.Errorf("%q: location %q", next, got)
		}
	}
}

func TestOAuthCallback_DeletionConfirmationNeverCarriesNext(t *testing.T) {
	nextFlowSetup(t)
	sc := "google:st-del:verifier:delete:6f1f7c55-5b0e-4a43-9a3e-2b7f1d5f2a11"
	forged := &http.Cookie{Name: oauthNextCookie, Value: encodeOAuthNextCookie("st-del", testNext)}
	rec := callbackWithNext(t, url.Values{"error": {"access_denied"}, "state": {"st-del"}}, sc, forged)
	if got := rec.Header().Get("Location"); got != config.Cfg.PublicBaseURL+"/app/login?error=oauth_failed" {
		t.Fatalf("location %q", got)
	}
	assertNextCookieCleared(t, rec)
}

func TestOAuthCallback_WithoutNextTouchesNoNextCookie(t *testing.T) {
	nextFlowSetup(t)
	state, sc, _ := startWithNext(t, "")
	rec := callbackWithNext(t, url.Values{"error": {"access_denied"}, "state": {state}}, sc, nil)
	if got := rec.Header().Get("Location"); got != config.Cfg.PublicBaseURL+"/app/login?error=oauth_failed" {
		t.Fatalf("location %q", got)
	}
	if _, ok := cookieMap(rec)[oauthNextCookie]; ok {
		t.Fatal("a flow without next must not emit the next cookie")
	}
}
