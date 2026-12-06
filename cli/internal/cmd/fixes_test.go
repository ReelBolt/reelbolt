package cmd

import (
	"strings"
	"testing"

	"github.com/ReelBolt/reelbolt/cli/internal/exitcode"
)

func TestPathParametersAreEscapedAndSmugglingRefused(t *testing.T) {
	stub := newStub(t)
	ok := run(stub.env(), "api", "call", "widgets.get", "--param", "widgetId=100%")
	if ok.code != 0 || stub.last.URL.EscapedPath() != "/api/public/v1/widgets/100%25" {
		t.Fatalf("100%% = %d %q path %v", ok.code, ok.stderr, stub.last.URL.EscapedPath())
	}
	stub.last = nil
	for _, value := range []string{"%2e%2e", "%2E", "%2f", "a/b", "..", ".", "a%2Fb"} {
		out := run(stub.env(), "api", "call", "widgets.get", "--param", "widgetId="+value)
		if out.code != exitcode.Usage || stub.last != nil {
			t.Fatalf("%q = %d sent=%v", value, out.code, stub.last != nil)
		}
	}
}

func TestQuietPrintsIDsAndPlainBodiesPassThrough(t *testing.T) {
	stub := newStub(t)
	stub.callBody = `{"id":"w1","name":"x"}`
	one := run(stub.env(), "--quiet", "api", "call", "widgets.get", "--param", "widgetId=w1")
	if one.stdout != "w1\n" {
		t.Fatalf("quiet = %q", one.stdout)
	}
	stub.callBody = `{"ids":["a","b"]}`
	many := run(stub.env(), "--quiet", "api", "call", "widgets.list")
	if many.stdout != "a\nb\n" {
		t.Fatalf("quiet ids = %q", many.stdout)
	}
	stub.callBody = "plain text\n"
	text := run(stub.env(), "api", "call", "widgets.list")
	if text.stdout != "plain text\n" {
		t.Fatalf("text = %q", text.stdout)
	}
}

func TestErrorMembersAndStatusMapping(t *testing.T) {
	stub := newStub(t)
	stub.callStatus = 403
	stub.callBody = `{"error":{"code":"insufficient_scope","message":"no","requiredScopes":["widgets.write"]}}`
	scope := run(stub.env(), "api", "call", "widgets.list")
	if scope.code != exitcode.Auth || !strings.Contains(scope.stderr, `requiredScopes: ["widgets.write"]`) {
		t.Fatalf("scope = %d %q", scope.code, scope.stderr)
	}
	stub.callBody = `{"error":{"code":"plan_gate","message":"no"}}`
	if gate := run(stub.env(), "api", "call", "widgets.list"); gate.code != exitcode.Refused {
		t.Fatalf("gate = %d", gate.code)
	}
	stub.callStatus = 500
	stub.callBody = `oops`
	if server := run(stub.env(), "api", "call", "widgets.list"); server.code != exitcode.Network || !strings.Contains(server.stderr, "server_error") {
		t.Fatalf("5xx = %d %q", server.code, server.stderr)
	}
}

func TestVerbosePrintsMethodPathStatusOnly(t *testing.T) {
	stub := newStub(t)
	out := run(stub.env(), "--verbose", "api", "call", "widgets.list")
	if !strings.Contains(out.stderr, "GET /api/public/v1/widgets -> 200") || strings.Contains(out.stderr, "rbk_secretvalue") {
		t.Fatalf("verbose = %q", out.stderr)
	}
}

func TestStdinBodyIsSentVerbatimAndDryRunShowsOnlyDigest(t *testing.T) {
	stub := newStub(t)
	body := `{"name":"@/etc/hostname","other":"@secret.json"}`
	out := runWithStdin(stub.env(), body, "api", "call", "widgets.create", "--stdin")
	if out.code != 0 || string(stub.lastBody) != body {
		t.Fatalf("stdin = %d sent %q", out.code, stub.lastBody)
	}
	dry := run(stub.env(), "--dry-run", "api", "call", "widgets.create", "--body", `{"name":"TOPSECRETBODY"}`)
	if strings.Contains(dry.stdout, "TOPSECRETBODY") || !strings.Contains(dry.stdout, "bodySha256") {
		t.Fatalf("dry-run = %q", dry.stdout)
	}
}

func TestIdempotencyKeyIsValidated(t *testing.T) {
	stub := newStub(t)
	for _, key := range []string{"bad\nkey", strings.Repeat("k", 256), "naïve"} {
		out := run(stub.env(), "api", "call", "widgets.create", "--body", `{}`, "--idempotency-key", key)
		if out.code != exitcode.Usage || !strings.Contains(out.stderr, "idempotency_key_invalid") {
			t.Fatalf("%q = %d %q", key, out.code, out.stderr)
		}
	}
}
