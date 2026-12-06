package main

import (
	"bytes"
	"encoding/hex"
	"os"
	"path/filepath"
	"testing"

	"github.com/ReelBolt/reelbolt/runner/internal/update"
)

const minimalManifest = `{"version":"1.0.0","channel":"stable","rolloutPercent":100,"artifacts":[{"os":"linux","arch":"amd64","format":"tarball","url":"https://downloads.reelbolt.ai/a.tar.gz","sha256":"0000000000000000000000000000000000000000000000000000000000000000","size":1}]}`

func TestSignMLDSAThenVerifyMLDSA(t *testing.T) {
	dir := t.TempDir()
	manifest := filepath.Join(dir, "manifest.json")
	if err := os.WriteFile(manifest, []byte(minimalManifest), 0o644); err != nil {
		t.Fatal(err)
	}
	priv, err := update.GenerateMLDSAKey()
	if err != nil {
		t.Fatal(err)
	}
	t.Setenv("TEST_MLDSA_KEY", hex.EncodeToString(priv.Bytes()))
	var out bytes.Buffer
	if err := cmdSignMLDSA([]string{"-manifest", manifest, "-key-env", "TEST_MLDSA_KEY"}, &out); err != nil {
		t.Fatal(err)
	}
	public := "pq:" + hex.EncodeToString(priv.PublicKey().Bytes())
	if err := cmdVerifyMLDSA([]string{"-manifest", manifest, "-public-key", public}, &out); err != nil {
		t.Fatalf("verify: %v", err)
	}
	other, _ := update.GenerateMLDSAKey()
	if err := cmdVerifyMLDSA([]string{"-manifest", manifest, "-public-key", "pq:" + hex.EncodeToString(other.PublicKey().Bytes())}, &out); err == nil {
		t.Fatal("a signature verified against the wrong key")
	}
}
