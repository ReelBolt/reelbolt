package identity

import (
	"crypto/mldsa"
	"errors"
	"testing"
)

func TestMLDSAKeyRoundTripsThroughTheKeyring(t *testing.T) {
	s := NewWithRing(t.TempDir(), newFakeRing(), nil)
	key, _ := mldsa.GenerateKey(mldsa.MLDSA65())
	if err := s.SaveMLDSA("dev-1", key); err != nil {
		t.Fatal(err)
	}
	got, err := s.LoadMLDSA("dev-1")
	if err != nil || !got.Equal(key) {
		t.Fatalf("load: %v", err)
	}
}

func TestMLDSAKeyFallsBackToA0600File(t *testing.T) {
	ring := newFakeRing()
	ring.setErr = errors.New("no session")
	ring.getErr = errors.New("no session")
	s := NewWithRing(t.TempDir(), ring, nil)
	key, _ := mldsa.GenerateKey(mldsa.MLDSA65())
	if err := s.SaveMLDSA("dev-1", key); err != nil {
		t.Fatal(err)
	}
	got, err := s.LoadMLDSA("dev-1")
	if err != nil || !got.Equal(key) {
		t.Fatalf("load: %v", err)
	}
}

func TestAnIdentityPairedBeforeMLDSAHasNoMLDSAKey(t *testing.T) {
	s := NewWithRing(t.TempDir(), newFakeRing(), nil)
	if err := s.Save("dev-1", testKey(t)); err != nil {
		t.Fatal(err)
	}
	if _, err := s.LoadMLDSA("dev-1"); !errors.Is(err, ErrNoKey) {
		t.Fatalf("got %v, want ErrNoKey", err)
	}
}

func TestDeleteRemovesTheMLDSAKey(t *testing.T) {
	s := NewWithRing(t.TempDir(), newFakeRing(), nil)
	key, _ := mldsa.GenerateKey(mldsa.MLDSA65())
	_ = s.SaveMLDSA("dev-1", key)
	if err := s.Delete("dev-1"); err != nil {
		t.Fatal(err)
	}
	if _, err := s.LoadMLDSA("dev-1"); !errors.Is(err, ErrNoKey) {
		t.Fatalf("got %v, want ErrNoKey", err)
	}
}
