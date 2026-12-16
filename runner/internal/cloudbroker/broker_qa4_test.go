package cloudbroker

import (
	"crypto/ed25519"
	"crypto/rand"
	"errors"
	"net/http"
	"sync/atomic"
	"testing"

	"github.com/ReelBolt/reelbolt/runner/internal/deviceapi"
)

func TestQA4SignInAfterTheBrokerStartedIsUsedWithoutARestart(t *testing.T) {
	f := newFakeHosted(t)
	_, priv, err := ed25519.GenerateKey(rand.Reader)
	if err != nil {
		t.Fatal(err)
	}
	var signedIn atomic.Bool
	b, err := Start(func() (*deviceapi.Client, error) {
		if !signedIn.Load() {
			return nil, errors.New("not paired")
		}
		return deviceapi.New(f.server.URL, "device-1", priv), nil
	}, nil)
	if err != nil {
		t.Fatal(err)
	}
	defer b.Close()

	before, _ := call(t, b, http.MethodGet, "/api/v1/device/cloud/account", "", nil)
	signedIn.Store(true)
	after, _ := call(t, b, http.MethodGet, "/api/v1/device/cloud/account", "", nil)

	if before.StatusCode != http.StatusUnauthorized || after.StatusCode != http.StatusOK || f.count() != 1 {
		t.Fatalf("before %d, after %d, upstream calls %d", before.StatusCode, after.StatusCode, f.count())
	}
}
