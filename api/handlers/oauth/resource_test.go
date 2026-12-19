package oauth

import (
	"encoding/base64"
	"net/http"
	"net/http/httptest"
	"net/url"
	"strings"
	"testing"

	"github.com/ReelBolt/reelbolt/config"
	"github.com/ReelBolt/reelbolt/models"
	"github.com/ReelBolt/reelbolt/services"
)

const testMCPURL = "https://reelbolt.test/mcp"

func TestParseResourceTable(t *testing.T) {
	old := config.Cfg.MCPPublicURL
	config.Cfg.MCPPublicURL = testMCPURL
	t.Cleanup(func() { config.Cfg.MCPPublicURL = old })

	cases := []struct {
		name    string
		raw     string
		present bool
		listing string
		ok      bool
	}{
		{"absent", "", false, "", true},
		{"bare url", testMCPURL, true, "", true},
		{"claude", testMCPURL + "/claude", true, "claude", true},
		{"chatgpt", testMCPURL + "/chatgpt", true, "chatgpt", true},
		{"microsoft", testMCPURL + "/microsoft", true, "microsoft", true},
		{"gemini", testMCPURL + "/gemini", true, "gemini", true},
		{"cursor", testMCPURL + "/cursor", true, "cursor", true},
		{"vscode", testMCPURL + "/vscode", true, "vscode", true},
		{"community", testMCPURL + "/community", true, "community", true},
		{"unknown id", testMCPURL + "/nope", true, "", false},
		{"trailing slash bare", testMCPURL + "/", true, "", false},
		{"trailing slash listing", testMCPURL + "/claude/", true, "", false},
		{"other host", "https://evil.test/mcp/claude", true, "", false},
		{"other host bare", "https://evil.test/mcp", true, "", false},
		{"query", testMCPURL + "/claude?x=1", true, "", false},
		{"empty query", testMCPURL + "/claude?", true, "", false},
		{"fragment", testMCPURL + "/claude#f", true, "", false},
		{"upper case id", testMCPURL + "/Claude", true, "", false},
		{"upper case host", "https://REELBOLT.test/mcp/claude", true, "", false},
		{"nested path", testMCPURL + "/claude/x", true, "", false},
		{"empty present", "", true, "", false},
		{"variant t5-flat", testMCPURL + "/microsoft/t5-flat", true, "microsoft", true},
		{"variant t5-full", testMCPURL + "/microsoft/t5-full", true, "microsoft", true},
		{"variant all-flat", testMCPURL + "/microsoft/all-flat", true, "microsoft", true},
		{"variant all-json", testMCPURL + "/microsoft/all-json", true, "microsoft", true},
		{"variant all", testMCPURL + "/microsoft/all", true, "microsoft", true},
		{"sixth variant", testMCPURL + "/microsoft/made-up", true, "", false},
		{"variant of another listing", testMCPURL + "/claude/all", true, "", false},
		{"variant without listing", testMCPURL + "/all", true, "", false},
		{"variant trailing slash", testMCPURL + "/microsoft/all/", true, "", false},
		{"variant nested", testMCPURL + "/microsoft/all/x", true, "", false},
		{"variant query", testMCPURL + "/microsoft/all?x=1", true, "", false},
		{"variant fragment", testMCPURL + "/microsoft/all#f", true, "", false},
		{"variant upper case", testMCPURL + "/microsoft/All", true, "", false},
		{"variant encoded slash", testMCPURL + "/microsoft%2Fall", true, "", false},
		{"variant other host", "https://evil.test/mcp/microsoft/all", true, "", false},
	}
	for _, c := range cases {
		t.Run(c.name, func(t *testing.T) {
			listing, ok := parseResource(c.raw, c.present)
			if listing != c.listing || ok != c.ok {
				t.Fatalf("parseResource(%q) = (%q, %v), want (%q, %v)", c.raw, listing, ok, c.listing, c.ok)
			}
		})
	}
}

func TestParseResourceWithoutConfiguredURLRefusesAnyValue(t *testing.T) {
	old := config.Cfg.MCPPublicURL
	config.Cfg.MCPPublicURL = ""
	t.Cleanup(func() { config.Cfg.MCPPublicURL = old })
	if _, ok := parseResource("https://x/mcp", true); ok {
		t.Fatal("a resource must be refused when no MCP public URL is configured")
	}
	if _, ok := parseResource("", false); !ok {
		t.Fatal("an absent resource must stay valid")
	}
}

// authorizeWithResource runs GET+POST authorize carrying resource (when non-empty).
func (h *harness) authorizeWithResource(t *testing.T, client *models.OAuthClient, resource string) (page string, code string, status int) {
	t.Helper()
	q := url.Values{
		"client_id":             {client.ClientID},
		"redirect_uri":          {testRedirectURI},
		"response_type":         {"code"},
		"scope":                 {"assistant.tools"},
		"state":                 {"s"},
		"code_challenge":        {testChallenge},
		"code_challenge_method": {"S256"},
	}
	if resource != "" {
		q.Set("resource", resource)
	}
	rec := httptest.NewRecorder()
	handleAuthorize(rec, h.request(http.MethodGet, "/oauth/authorize?"+q.Encode(), nil, ""))
	if rec.Code != http.StatusOK {
		return rec.Body.String(), "", rec.Code
	}
	sealed := consentFromPage(t, rec.Body.String())
	post := httptest.NewRecorder()
	handleAuthorizeDecision(post, h.request(http.MethodPost, "/oauth/authorize",
		url.Values{"consent": {sealed}, "decision": {"allow"}}, ""))
	if post.Code != http.StatusFound {
		t.Fatalf("decision status = %d: %s", post.Code, post.Body.String())
	}
	return rec.Body.String(), queryParam(t, post.Header().Get("Location"), "code"), rec.Code
}

func (h *harness) token(form url.Values) *httptest.ResponseRecorder {
	rec := httptest.NewRecorder()
	handleToken(rec, h.anonymous(http.MethodPost, "/oauth/token", form, ""))
	return rec
}

func TestResourceCarriesThroughAuthorizeTokenAndRefresh(t *testing.T) {
	cases := []struct{ name, resource, listing string }{
		{"no resource", "", ""},
		{"bare", testMCPURL, ""},
		{"claude", testMCPURL + "/claude", "claude"},
		{"vscode", testMCPURL + "/vscode", "vscode"},
		{"microsoft", testMCPURL + "/microsoft", "microsoft"},
		{"t5-flat", testMCPURL + "/microsoft/t5-flat", "microsoft"},
		{"t5-full", testMCPURL + "/microsoft/t5-full", "microsoft"},
		{"all-flat", testMCPURL + "/microsoft/all-flat", "microsoft"},
		{"all-json", testMCPURL + "/microsoft/all-json", "microsoft"},
		{"all", testMCPURL + "/microsoft/all", "microsoft"},
	}
	for _, c := range cases {
		t.Run(c.name, func(t *testing.T) {
			h := newHarness(t)
			config.Cfg.MCPPublicURL = testMCPURL
			client := h.registerClient("none")

			page, code, _ := h.authorizeWithResource(t, client, c.resource)
			if name := listingDisplayName(c.listing); name != "" && !strings.Contains(page, name+" connector directory") {
				t.Fatalf("consent page does not name %q", name)
			}
			if c.listing == "" && strings.Contains(page, "connector directory") {
				t.Fatal("consent page names a directory although no listing is set")
			}

			form := tokenForm(client, url.Values{"code": {code}})
			if c.resource != "" {
				form.Set("resource", c.resource)
			}
			rec := h.token(form)
			if rec.Code != http.StatusOK {
				t.Fatalf("token status = %d: %s", rec.Code, rec.Body.String())
			}
			resp := decodeTokenResponse(t, rec.Body.String())
			claims, err := services.ValidateToken(resp.AccessToken)
			if err != nil {
				t.Fatalf("validate: %v", err)
			}
			if claims.McpListing != c.listing {
				t.Fatalf("mcpListing = %q, want %q", claims.McpListing, c.listing)
			}
			if c.listing == "" {
				if strings.Contains(decodePayload(t, resp.AccessToken), "mcpListing") {
					t.Fatal("mcpListing claim must be omitted when there is no listing")
				}
			}

			// Refresh keeps the listing, with and without restating the resource.
			for _, restate := range []string{"", c.resource} {
				rf := url.Values{"grant_type": {"refresh_token"}, "client_id": {client.ClientID}, "refresh_token": {resp.RefreshToken}}
				if restate != "" {
					rf.Set("resource", restate)
				}
				rrec := h.token(rf)
				if rrec.Code != http.StatusOK {
					t.Fatalf("refresh status = %d: %s", rrec.Code, rrec.Body.String())
				}
				resp = decodeTokenResponse(t, rrec.Body.String())
				rc, err := services.ValidateToken(resp.AccessToken)
				if err != nil || rc.McpListing != c.listing {
					t.Fatalf("refreshed mcpListing = %q (err %v), want %q", rc.McpListing, err, c.listing)
				}
			}
			if c.listing != "" {
				for _, row := range h.store.refresh {
					if listingValue(row.McpListing) != c.listing {
						t.Fatalf("stored refresh row listing = %q, want %q", listingValue(row.McpListing), c.listing)
					}
				}
			}
		})
	}
}

func TestAuthorizeRefusesInvalidTarget(t *testing.T) {
	h := newHarness(t)
	config.Cfg.MCPPublicURL = testMCPURL
	client := h.registerClient("none")
	for _, bad := range []string{testMCPURL + "/nope", testMCPURL + "/", "https://evil.test/mcp", testMCPURL + "/claude?x=1", testMCPURL + "/microsoft/made-up"} {
		page, _, status := h.authorizeWithResource(t, client, bad)
		if status != http.StatusBadRequest || !strings.Contains(page, "invalid_target") {
			t.Fatalf("resource %q: status %d, body %q; want 400 invalid_target", bad, status, page)
		}
	}
}

func TestTokenAndRefreshRefuseAMismatchedResource(t *testing.T) {
	h := newHarness(t)
	config.Cfg.MCPPublicURL = testMCPURL
	client := h.registerClient("none")

	for _, mismatch := range []string{testMCPURL, testMCPURL + "/chatgpt", testMCPURL + "/bogus", "https://evil.test/mcp", testMCPURL + "/microsoft/all", testMCPURL + "/microsoft/made-up"} {
		_, code, _ := h.authorizeWithResource(t, client, testMCPURL+"/claude")
		form := tokenForm(client, url.Values{"code": {code}, "resource": {mismatch}})
		rec := h.token(form)
		if rec.Code != http.StatusBadRequest || decodeOAuthError(t, rec.Body.String()) != "invalid_target" {
			t.Fatalf("code with resource %q: %d %s; want 400 invalid_target", mismatch, rec.Code, rec.Body.String())
		}
		// The code was not consumed by the refusal: the right resource still works.
		ok := h.token(tokenForm(client, url.Values{"code": {code}, "resource": {testMCPURL + "/claude"}}))
		if ok.Code != http.StatusOK {
			t.Fatalf("retry with the right resource = %d: %s", ok.Code, ok.Body.String())
		}
		refresh := decodeTokenResponse(t, ok.Body.String()).RefreshToken
		rrec := h.token(url.Values{"grant_type": {"refresh_token"}, "client_id": {client.ClientID},
			"refresh_token": {refresh}, "resource": {mismatch}})
		if rrec.Code != http.StatusBadRequest || decodeOAuthError(t, rrec.Body.String()) != "invalid_target" {
			t.Fatalf("refresh with resource %q: %d %s; want 400 invalid_target", mismatch, rrec.Code, rrec.Body.String())
		}
	}
}

// decodePayload returns the raw JSON payload of a JWT, for asserting a claim is absent.
func decodePayload(t *testing.T, token string) string {
	t.Helper()
	parts := strings.Split(token, ".")
	if len(parts) != 3 {
		t.Fatalf("not a JWT: %q", token)
	}
	b, err := base64.RawURLEncoding.DecodeString(parts[1])
	if err != nil {
		t.Fatalf("decode payload: %v", err)
	}
	return string(b)
}

func TestRepeatedResourceIsRefusedEverywhere(t *testing.T) {
	h := newHarness(t)
	config.Cfg.MCPPublicURL = testMCPURL
	client := h.registerClient("none")
	res := testMCPURL + "/claude"

	// authorize
	q := url.Values{
		"client_id": {client.ClientID}, "redirect_uri": {testRedirectURI}, "response_type": {"code"},
		"scope": {"assistant.tools"}, "state": {"s"}, "code_challenge": {testChallenge},
		"code_challenge_method": {"S256"}, "resource": {res, res},
	}
	rec := httptest.NewRecorder()
	handleAuthorize(rec, h.request(http.MethodGet, "/oauth/authorize?"+q.Encode(), nil, ""))
	if rec.Code != http.StatusBadRequest || !strings.Contains(rec.Body.String(), "invalid_target") {
		t.Fatalf("authorize repeated resource: %d %s; want 400 invalid_target", rec.Code, rec.Body.String())
	}

	// token
	_, code, _ := h.authorizeWithResource(t, client, res)
	form := tokenForm(client, url.Values{"code": {code}, "resource": {res, res}})
	trec := h.token(form)
	if trec.Code != http.StatusBadRequest || decodeOAuthError(t, trec.Body.String()) != "invalid_target" {
		t.Fatalf("token repeated resource: %d %s", trec.Code, trec.Body.String())
	}
	ok := h.token(tokenForm(client, url.Values{"code": {code}, "resource": {res}}))
	if ok.Code != http.StatusOK {
		t.Fatalf("code must survive the refusal: %d %s", ok.Code, ok.Body.String())
	}

	// refresh, and the refresh token is still usable after the refusal
	refresh := decodeTokenResponse(t, ok.Body.String()).RefreshToken
	rrec := h.token(url.Values{"grant_type": {"refresh_token"}, "client_id": {client.ClientID},
		"refresh_token": {refresh}, "resource": {res, res}})
	if rrec.Code != http.StatusBadRequest || decodeOAuthError(t, rrec.Body.String()) != "invalid_target" {
		t.Fatalf("refresh repeated resource: %d %s", rrec.Code, rrec.Body.String())
	}
	again := h.token(url.Values{"grant_type": {"refresh_token"}, "client_id": {client.ClientID}, "refresh_token": {refresh}})
	if again.Code != http.StatusOK {
		t.Fatalf("refresh token must stay usable after a refused refresh: %d %s", again.Code, again.Body.String())
	}
}

func TestRefreshTokenSurvivesAMismatchedResourceRefusal(t *testing.T) {
	h := newHarness(t)
	config.Cfg.MCPPublicURL = testMCPURL
	client := h.registerClient("none")
	res := testMCPURL + "/claude"
	_, code, _ := h.authorizeWithResource(t, client, res)
	refresh := decodeTokenResponse(t, h.token(tokenForm(client, url.Values{"code": {code}})).Body.String()).RefreshToken

	bad := h.token(url.Values{"grant_type": {"refresh_token"}, "client_id": {client.ClientID},
		"refresh_token": {refresh}, "resource": {testMCPURL + "/chatgpt"}})
	if bad.Code != http.StatusBadRequest || decodeOAuthError(t, bad.Body.String()) != "invalid_target" {
		t.Fatalf("mismatched refresh: %d %s", bad.Code, bad.Body.String())
	}
	good := h.token(url.Values{"grant_type": {"refresh_token"}, "client_id": {client.ClientID}, "refresh_token": {refresh}})
	if good.Code != http.StatusOK {
		t.Fatalf("refresh token must survive the refusal: %d %s", good.Code, good.Body.String())
	}
}

func TestUnboundCodeRefusesAListingResource(t *testing.T) {
	h := newHarness(t)
	config.Cfg.MCPPublicURL = testMCPURL
	client := h.registerClient("none")
	for _, authz := range []string{"", testMCPURL} {
		_, code, _ := h.authorizeWithResource(t, client, authz)
		rec := h.token(tokenForm(client, url.Values{"code": {code}, "resource": {testMCPURL + "/claude"}}))
		if rec.Code != http.StatusBadRequest || decodeOAuthError(t, rec.Body.String()) != "invalid_target" {
			t.Fatalf("unbound code (authorized with %q) redeemed with a listing: %d %s", authz, rec.Code, rec.Body.String())
		}
	}
}
