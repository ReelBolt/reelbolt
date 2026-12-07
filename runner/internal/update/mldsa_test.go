package update

import (
	"context"
	"errors"
	"net/http"
	"net/http/httptest"
	"strings"
	"testing"
)

type dualFixture struct {
	rel   *testRelease
	pq    PQKeySet
	pqSig []byte
}

func newDualFixture(t *testing.T) dualFixture {
	t.Helper()
	rel := newTestRelease(t, releaseOptions{})
	priv, err := GenerateMLDSAKey()
	if err != nil {
		t.Fatalf("generate: %v", err)
	}
	sig, err := SignManifestMLDSA(rel.Raw, priv)
	if err != nil {
		t.Fatalf("sign: %v", err)
	}
	return dualFixture{
		rel:   rel,
		pq:    PQKeySet{{ID: "pq", Public: priv.PublicKey()}},
		pqSig: []byte(EncodePQSignature(sig)),
	}
}

func TestDualSignatureAcceptedWhenBothVerify(t *testing.T) {
	f := newDualFixture(t)
	if _, err := VerifyManifestDual(f.rel.Raw, []byte(EncodeSignature(f.rel.Sig)), f.pqSig, f.rel.KeySet, f.pq, true); err != nil {
		t.Fatalf("dual: %v", err)
	}
}

func TestEd25519OnlyAcceptedWhenPQNotRequired(t *testing.T) {
	f := newDualFixture(t)
	sig := []byte(EncodeSignature(f.rel.Sig))
	if _, err := VerifyManifestDual(f.rel.Raw, sig, nil, f.rel.KeySet, f.pq, false); err != nil {
		t.Fatalf("ed25519 only with require off: %v", err)
	}
	if _, err := VerifyManifestDual(f.rel.Raw, sig, f.pqSig, f.rel.KeySet, nil, true); err != nil {
		t.Fatalf("no ML-DSA key compiled in: %v", err)
	}
}

func TestEd25519OnlyRefusedWhenPQRequired(t *testing.T) {
	f := newDualFixture(t)
	_, err := VerifyManifestDual(f.rel.Raw, []byte(EncodeSignature(f.rel.Sig)), nil, f.rel.KeySet, f.pq, true)
	if !errors.Is(err, ErrPQSignatureMissing) {
		t.Fatalf("got %v", err)
	}
}

func TestBadMLDSASignatureIsRefusedNotSkipped(t *testing.T) {
	f := newDualFixture(t)
	sig := []byte(EncodeSignature(f.rel.Sig))
	other, _ := GenerateMLDSAKey()
	forged, _ := SignManifestMLDSA(f.rel.Raw, other)
	for name, pqSig := range map[string][]byte{
		"wrong key": []byte(EncodePQSignature(forged)),
		"tampered":  flipByte(f.pqSig),
	} {
		_, err := VerifyManifestDual(f.rel.Raw, sig, pqSig, f.rel.KeySet, f.pq, false)
		if !errors.Is(err, ErrPQSignature) {
			t.Fatalf("%s: got %v", name, err)
		}
	}
	_, err := VerifyManifestDual(append([]byte(" "), f.rel.Raw...), sig, f.pqSig, f.rel.KeySet, f.pq, false)
	if err == nil {
		t.Fatal("tampered manifest accepted")
	}
}

func TestWrongAlgorithmIdentifierIsRefused(t *testing.T) {
	f := newDualFixture(t)
	bad := []byte(strings.Replace(string(f.pqSig), "ml-dsa-65:", "ml-dsa-44:", 1))
	_, err := VerifyManifestDual(f.rel.Raw, []byte(EncodeSignature(f.rel.Sig)), bad, f.rel.KeySet, f.pq, false)
	if !errors.Is(err, ErrPQAlgorithm) {
		t.Fatalf("got %v", err)
	}
}

func TestOldClientAcceptsDualSignedManifest(t *testing.T) {
	f := newDualFixture(t)
	if _, err := VerifyManifest(f.rel.Raw, []byte(EncodeSignature(f.rel.Sig)), f.rel.KeySet); err != nil {
		t.Fatalf("Ed25519-only verifier: %v", err)
	}
}

func TestFetchManifestChecksTheMLDSAFile(t *testing.T) {
	f := newDualFixture(t)
	serve := func(pq []byte) *Host {
		mux := http.NewServeMux()
		mux.HandleFunc("/stable/manifest.json", func(w http.ResponseWriter, _ *http.Request) { _, _ = w.Write(f.rel.Raw) })
		mux.HandleFunc("/stable/manifest.json.sig", func(w http.ResponseWriter, _ *http.Request) {
			_, _ = w.Write([]byte(EncodeSignature(f.rel.Sig)))
		})
		mux.HandleFunc("/stable/manifest.json"+PQSignatureSuffix, func(w http.ResponseWriter, r *http.Request) {
			if pq == nil {
				http.NotFound(w, r)
				return
			}
			_, _ = w.Write(pq)
		})
		srv := httptest.NewServer(mux)
		t.Cleanup(srv.Close)
		return &Host{BaseURL: srv.URL, Channel: "stable", DevHosts: []string{mustHost(t, srv.URL)}, PQKeys: f.pq}
	}
	if _, _, err := serve(f.pqSig).FetchManifest(context.Background(), f.rel.KeySet); err != nil {
		t.Fatalf("dual fetch: %v", err)
	}
	if _, _, err := serve(nil).FetchManifest(context.Background(), f.rel.KeySet); err != nil {
		t.Fatalf("ed25519-only fetch: %v", err)
	}
	h := serve(nil)
	h.RequirePQ = true
	if _, _, err := h.FetchManifest(context.Background(), f.rel.KeySet); !errors.Is(err, ErrPQSignatureMissing) {
		t.Fatalf("required: %v", err)
	}
}

func flipByte(file []byte) []byte {
	out := append([]byte(nil), file...)
	i := len(AlgMLDSA65) + 20
	if out[i] == 'A' {
		out[i] = 'B'
	} else {
		out[i] = 'A'
	}
	return out
}
