package handlers

import (
	"bytes"
	"context"
	"log"
	"net/http"
	"net/http/httptest"
	"os"
	"strings"
	"testing"
)

func TestOAuthRequestLogIsMounted(t *testing.T) {
	prev := Router
	t.Cleanup(func() { Router = prev })
	NewHandler()
	RegisterHandlers()

	var buf bytes.Buffer
	log.SetOutput(&buf)
	t.Cleanup(func() { log.SetOutput(os.Stderr) })

	req := httptest.NewRequestWithContext(context.Background(), http.MethodGet, "/oauth/authorize?state=CANARY_state", nil)
	rec := httptest.NewRecorder()
	Router.ServeHTTP(rec, req)

	out := buf.String()
	if rec.Code != http.StatusFound {
		t.Fatalf("want the sign-in redirect, got %d", rec.Code)
	}
	if strings.Count(out, "oauth request: method=GET path=/oauth/authorize status=302") != 1 || strings.Contains(out, "CANARY") {
		t.Fatalf("unexpected log: %s", out)
	}
}
