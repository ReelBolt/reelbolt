package identity

import (
	"errors"
	"testing"
)

func TestSecretStoreRoundTrip(t *testing.T) {
	ring := newFakeRing()
	s := newSecretStoreWithRing(ring)

	if _, err := s.Get(TranscriptionKeyUser); !errors.Is(err, ErrNoSecret) {
		t.Fatalf("Get before Set = %v, want ErrNoSecret", err)
	}
	if err := s.Set(TranscriptionKeyUser, "value-1"); err != nil {
		t.Fatal(err)
	}
	if v, err := s.Get(TranscriptionKeyUser); err != nil || v != "value-1" {
		t.Fatalf("Get = %q, %v", v, err)
	}
	if err := s.Delete(TranscriptionKeyUser); err != nil {
		t.Fatal(err)
	}
	if err := s.Delete(TranscriptionKeyUser); err != nil {
		t.Fatalf("second Delete = %v, want nil", err)
	}
	if _, err := s.Get(TranscriptionKeyUser); !errors.Is(err, ErrNoSecret) {
		t.Fatalf("Get after Delete = %v", err)
	}
}
