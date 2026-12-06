package deviceapi

import (
	"crypto/ed25519"
	"crypto/mldsa"
	"errors"
	"io/fs"
	"os"
	"path/filepath"
	"strings"
	"testing"

	"github.com/ReelBolt/reelbolt/runner/internal/identity"
)

type fakeStore struct {
	ed    ed25519.PrivateKey
	pq    *mldsa.PrivateKey
	pqErr error
}

func (f fakeStore) Load(string) (ed25519.PrivateKey, error)     { return f.ed, nil }
func (f fakeStore) LoadMLDSA(string) (*mldsa.PrivateKey, error) { return f.pq, f.pqErr }

func TestNewFromStoreSignsWithMLDSAWhenAKeyIsStored(t *testing.T) {
	pq, _ := mldsa.GenerateKey(mldsa.MLDSA65())
	c, err := NewFromStore("https://app.reelbolt.ai", goldenDeviceID, fakeStore{ed: goldenKey(), pq: pq})
	if err != nil {
		t.Fatal(err)
	}
	if c.Signer.MLDSAKey == nil {
		t.Fatal("the stored ML-DSA key was not used")
	}
}

func TestNewFromStoreFallsBackOnlyWhenThereIsNoMLDSAKey(t *testing.T) {
	c, err := NewFromStore("https://app.reelbolt.ai", goldenDeviceID, fakeStore{ed: goldenKey(), pqErr: identity.ErrNoKey})
	if err != nil || c.Signer.MLDSAKey != nil {
		t.Fatalf("old identity: %v", err)
	}
	if _, err := NewFromStore("https://app.reelbolt.ai", goldenDeviceID, fakeStore{ed: goldenKey(), pqErr: errors.New("corrupt")}); err == nil {
		t.Fatal("a corrupt ML-DSA key was silently ignored")
	}
}

func TestNoClientIsBuiltOutsideTheStoreConstructor(t *testing.T) {
	root := filepath.Join("..", "..")
	err := filepath.WalkDir(root, func(path string, d fs.DirEntry, err error) error {
		if err != nil || d.IsDir() || !strings.HasSuffix(path, ".go") || strings.HasSuffix(path, "_test.go") {
			return err
		}
		if strings.Contains(filepath.ToSlash(path), "internal/deviceapi/") {
			return nil
		}
		src := string(mustRead(t, path))
		if strings.Contains(src, "deviceapi.New(") || strings.Contains(src, "deviceapi.Signer{") {
			t.Errorf("%s builds a device client without NewFromStore", path)
		}
		return nil
	})
	if err != nil {
		t.Fatal(err)
	}
}

func mustRead(t *testing.T, path string) []byte {
	t.Helper()
	b, err := os.ReadFile(path)
	if err != nil {
		t.Fatal(err)
	}
	return b
}
