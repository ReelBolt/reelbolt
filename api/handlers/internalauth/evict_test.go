package internalauth

import (
	"context"
	"net/http"
	"net/http/httptest"
	"strings"
	"testing"

	"github.com/google/uuid"
)

func call(t *testing.T, secret, header, body string) (int, []uuid.UUID, []uuid.UUID) {
	t.Helper()
	var users, orgs []uuid.UUID
	oldToken, oldUser, oldOrg := token, evictUser, evictOrganization
	t.Cleanup(func() { token, evictUser, evictOrganization = oldToken, oldUser, oldOrg })
	token = func() string { return secret }
	evictUser = func(id uuid.UUID) { users = append(users, id) }
	evictOrganization = func(id uuid.UUID) { orgs = append(orgs, id) }
	req := httptest.NewRequestWithContext(context.Background(), "POST", "/internal/auth/evict", strings.NewReader(body))
	if header != "" {
		req.Header.Set("Authorization", header)
	}
	rec := httptest.NewRecorder()
	handleEvict(rec, req)
	return rec.Code, users, orgs
}

func TestEvict_DropsTheUserAndOrganizationCaches(t *testing.T) {
	u, o := uuid.New(), uuid.New()
	code, users, orgs := call(t, "s3cret", "Bearer s3cret", `{"userId":"`+u.String()+`","organizationId":"`+o.String()+`"}`)
	if code != http.StatusNoContent || len(users) != 1 || users[0] != u || len(orgs) != 1 || orgs[0] != o {
		t.Fatalf("code=%d users=%v orgs=%v", code, users, orgs)
	}
}

func TestEvict_RefusesWithoutTheSharedToken(t *testing.T) {
	body := `{"userId":"` + uuid.NewString() + `"}`
	for name, tc := range map[string]struct {
		secret, header string
		want           int
	}{
		"not configured": {"", "Bearer x", http.StatusNotFound},
		"no header":      {"s3cret", "", http.StatusUnauthorized},
		"wrong token":    {"s3cret", "Bearer nope", http.StatusUnauthorized},
	} {
		code, users, _ := call(t, tc.secret, tc.header, body)
		if code != tc.want || len(users) != 0 {
			t.Fatalf("%s: code=%d evicted=%d", name, code, len(users))
		}
	}
}

func TestEvict_NeedsATarget(t *testing.T) {
	if code, _, _ := call(t, "s3cret", "Bearer s3cret", `{}`); code != http.StatusBadRequest {
		t.Fatalf("got %d", code)
	}
}
