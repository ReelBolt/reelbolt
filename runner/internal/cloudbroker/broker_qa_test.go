package cloudbroker

import (
	"bufio"
	"fmt"
	"io"
	"net"
	"net/http"
	"strings"
	"testing"
	"time"
)

func rawRequest(t *testing.T, b *Broker, requestLine string, headers ...string) int {
	t.Helper()
	conn, err := (&net.Dialer{}).DialContext(t.Context(), "tcp", strings.TrimPrefix(b.URL(), "http://"))
	if err != nil {
		t.Fatal(err)
	}
	defer conn.Close()
	_ = conn.SetDeadline(time.Now().Add(5 * time.Second))
	msg := requestLine + "\r\nHost: " + strings.TrimPrefix(b.URL(), "http://") + "\r\nAuthorization: Bearer " + b.Token() + "\r\n"
	for _, h := range headers {
		msg += h + "\r\n"
	}
	msg += "Connection: close\r\n\r\n"
	if _, err := io.WriteString(conn, msg); err != nil {
		t.Fatal(err)
	}
	resp, err := http.ReadResponse(bufio.NewReader(conn), nil)
	if err != nil {
		t.Fatal(err)
	}
	defer resp.Body.Close()
	return resp.StatusCode
}

func TestQARawTargetsCannotEscapeTheAllowList(t *testing.T) {
	f := newFakeHosted(t)
	b := startBroker(t, f)
	targets := []string{
		"GET /api/v1/device/cloud/jobs/.. HTTP/1.1",
		"GET /api/v1/device/cloud/jobs/../../me HTTP/1.1",
		"GET /api/v1/device/cloud/jobs/%2e%2e HTTP/1.1",
		"GET /api/v1/device/cloud/jobs/%2E%2E%2Fme HTTP/1.1",
		"GET /api/v1/device/cloud/jobs/a%2fb HTTP/1.1",
		"GET /api/v1/device/cloud/jobs/a%5cb HTTP/1.1",
		"GET /api/v1/device/cloud/jobs/a\\b HTTP/1.1",
		"GET /api/v1/device/cloud/%61ccount HTTP/1.1",
		"GET //api/v1/device/cloud/account HTTP/1.1",
		"GET /api/v1/device/cloud//account HTTP/1.1",
		"GET /api/v1/device/cloud/./account HTTP/1.1",
		"GET /API/v1/device/cloud/account HTTP/1.1",
		"GET /api/v1/device/cloud/account/ HTTP/1.1",
		"GET /api/v1/device/cloud/account%00 HTTP/1.1",
		"GET /api/v1/device/cloud/account;x=1 HTTP/1.1",
		"GET /api/v1/device/cloud/account# HTTP/1.1",
		"GET /api/v1/device/cloud/jobs/" + strings.Repeat("a", 65) + " HTTP/1.1",
		"GET http://evil.example/api/v1/device/me HTTP/1.1",
		"GET * HTTP/1.1",
		"CONNECT evil.example:443 HTTP/1.1",
	}
	for _, target := range targets {
		if status := rawRequest(t, b, target); status < 400 {
			t.Errorf("%q answered %d", target, status)
		}
	}
	if n := f.count(); n != 0 {
		t.Fatalf("%d refused requests reached the hosted API", n)
	}
}

func TestQAAbsoluteURLAndHostHeaderGoOnlyToTheDeviceAPI(t *testing.T) {
	f := newFakeHosted(t)
	b := startBroker(t, f)
	if status := rawRequest(t, b, "GET http://evil.example/api/v1/device/cloud/account HTTP/1.1"); status != http.StatusOK {
		t.Fatalf("absolute form answered %d", status)
	}
	if status := rawRequest(t, b, "GET /api/v1/device/cloud/account HTTP/1.1", "X-Forwarded-Host: evil.example"); status != http.StatusOK {
		t.Fatalf("forwarded host answered %d", status)
	}
	if f.count() != 2 {
		t.Fatalf("calls %d", f.count())
	}
	last := f.last()
	if last.path != "/api/v1/device/cloud/account" || last.header.Get("X-Forwarded-Host") != "" {
		t.Fatalf("forwarded %+v", last)
	}
}

func TestQAHostedRedirectIsNotFollowed(t *testing.T) {
	f := newFakeHosted(t)
	f.status = http.StatusFound
	b := startBroker(t, f)
	resp, _ := call(t, b, http.MethodGet, "/api/v1/device/cloud/account", "", nil)
	if resp.StatusCode != http.StatusFound || f.count() != 1 {
		t.Fatalf("status %d calls %d", resp.StatusCode, f.count())
	}
}

func TestQATokenIsLongRandomAndCaseOfSchemeOnly(t *testing.T) {
	f := newFakeHosted(t)
	b := startBroker(t, f)
	if len(b.Token()) < 43 {
		t.Fatalf("token %d chars", len(b.Token()))
	}
	for _, auth := range []string{
		"bearer " + b.Token(),
		"BEARER " + b.Token(),
	} {
		resp, _ := call(t, b, http.MethodGet, "/api/v1/device/cloud/account", "", map[string]string{"Authorization": auth})
		if resp.StatusCode != http.StatusOK {
			t.Fatalf("%q -> %d", auth[:7], resp.StatusCode)
		}
	}
	for _, auth := range []string{
		"Bearer " + strings.ToUpper(b.Token()),
		"Bearer  " + b.Token(),
		"Bearer " + b.Token()[:len(b.Token())-1],
	} {
		resp, _ := call(t, b, http.MethodGet, "/api/v1/device/cloud/account", "", map[string]string{"Authorization": auth})
		if resp.StatusCode != http.StatusUnauthorized {
			t.Fatalf("variant answered %d", resp.StatusCode)
		}
	}
	if f.count() != 2 {
		t.Fatalf("calls %d", f.count())
	}
}

func TestQAServerLevelOptionsStarIsNotForwarded(t *testing.T) {
	f := newFakeHosted(t)
	b := startBroker(t, f)
	_ = rawRequest(t, b, "OPTIONS * HTTP/1.1")
	if f.count() != 0 {
		t.Fatal("OPTIONS * reached the hosted API")
	}
}

func TestQABrokerURLIsLoopbackIPv4WithRandomPort(t *testing.T) {
	f := newFakeHosted(t)
	a := startBroker(t, f)
	c := startBroker(t, f)
	if !strings.HasPrefix(a.URL(), "http://127.0.0.1:") || a.URL() == c.URL() {
		t.Fatalf("urls %s %s", a.URL(), c.URL())
	}
	host, _, _ := net.SplitHostPort(strings.TrimPrefix(a.URL(), "http://"))
	if host != "127.0.0.1" {
		t.Fatal(fmt.Sprint("host ", host))
	}
}
