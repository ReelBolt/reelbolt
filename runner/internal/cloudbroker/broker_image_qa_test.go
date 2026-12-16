package cloudbroker

import (
	"encoding/base64"
	"math/rand"
	"net/http"
	"strings"
	"testing"

	"github.com/ReelBolt/reelbolt/runner/internal/deviceapi"
)

const (
	maxImageSourceBytes = 3096576
	farPastAnySource    = 64 << 20
	imageStartPath      = "/api/v1/device/cloud/image/start"
)

func imageEditBody(sourceBytes int) string {
	raw := make([]byte, sourceBytes)
	rand.New(rand.NewSource(7)).Read(raw)
	source := base64.StdEncoding.EncodeToString(raw)
	return `{"mode":"edit","prompt":"x","acceptCredits":2,"sourceImage":"` + source + `"}`
}

func TestImageEditAtMaximumSourceIsForwarded(t *testing.T) {
	f := newFakeHosted(t)
	b := startBroker(t, f)
	body := imageEditBody(maxImageSourceBytes)

	resp, _ := call(t, b, http.MethodPost, imageStartPath, body, nil)

	if resp.StatusCode != http.StatusOK || f.count() != 1 || len(f.last().body) != len(body) {
		t.Fatalf("got %d, forwarded %d calls", resp.StatusCode, f.count())
	}
}

func TestImageBodyStaysBounded(t *testing.T) {
	f := newFakeHosted(t)
	b := startBroker(t, f)

	resp, _ := call(t, b, http.MethodPost, imageStartPath, strings.Repeat("a", farPastAnySource), nil)

	if resp.StatusCode != http.StatusRequestEntityTooLarge || f.count() != 0 {
		t.Fatalf("got %d, forwarded %d calls", resp.StatusCode, f.count())
	}
}

func TestImageBodyOverFourMiBIsRefusedWithNamedError(t *testing.T) {
	f := newFakeHosted(t)
	b := startBroker(t, f)

	resp, body := call(t, b, http.MethodPost, imageStartPath, strings.Repeat("a", deviceapi.MaxBodyBytes+1), nil)

	if resp.StatusCode != http.StatusRequestEntityTooLarge || !strings.Contains(string(body), "too_large") || f.count() != 0 {
		t.Fatalf("got %d %s, forwarded %d calls", resp.StatusCode, body, f.count())
	}
}
