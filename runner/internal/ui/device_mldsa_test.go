package ui

import (
	"crypto/ed25519"
	"crypto/mldsa"
	"testing"

	"github.com/ReelBolt/reelbolt/runner/internal/identity"
	"github.com/zalando/go-keyring"
)

type mldsaMemRing struct{ m map[string]string }

func (r *mldsaMemRing) Set(service, user, secret string) error {
	r.m[service+"/"+user] = secret
	return nil
}

func (r *mldsaMemRing) Get(service, user string) (string, error) {
	v, ok := r.m[service+"/"+user]
	if !ok {
		return "", keyring.ErrNotFound
	}
	return v, nil
}

func (r *mldsaMemRing) Delete(service, user string) error {
	delete(r.m, service+"/"+user)
	return nil
}

func TestDeviceClientSignsWithTheStoredMLDSAKey(t *testing.T) {
	// Given a device paired with both an Ed25519 and an ML-DSA-65 key
	keys := identity.NewWithRing(t.TempDir(), &mldsaMemRing{m: map[string]string{}}, nil)
	_, priv, err := ed25519.GenerateKey(nil)
	if err != nil {
		t.Fatal(err)
	}
	pq, err := mldsa.GenerateKey(mldsa.MLDSA65())
	if err != nil {
		t.Fatal(err)
	}
	if err := keys.Save("dev-1", priv); err != nil {
		t.Fatal(err)
	}
	if err := keys.SaveMLDSA("dev-1", pq); err != nil {
		t.Fatal(err)
	}
	s, cleanup := newTestShell(t, func(o *Options) {
		o.Keys = keys
		o.Config.APIBaseURL = "https://app.reelbolt.ai"
	})
	defer cleanup()

	// When the shell builds its device API client
	client, err := s.deviceClient()
	if err != nil {
		t.Fatalf("deviceClient: %v", err)
	}

	// Then the client signs with the stored ML-DSA key
	if client.Signer.MLDSAKey == nil {
		t.Fatal("deviceClient signs Ed25519-only; the server answers MissingPostQuantumSignature for an ML-DSA-paired device")
	}
}
