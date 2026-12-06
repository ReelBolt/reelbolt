package update

import (
	"crypto/mldsa"
	"crypto/rand"
	"encoding/base64"
	"encoding/hex"
	"errors"
	"fmt"
	"os"
	"strings"
)

var (
	ErrPQSignature        = errors.New("update: the ML-DSA manifest signature does not verify")
	ErrPQSignatureMissing = errors.New("update: the manifest has no ML-DSA signature but this build requires one")
	ErrPQAlgorithm        = errors.New("update: the ML-DSA signature names an algorithm this build does not accept")
)

const (
	AlgMLDSA65 = "ml-dsa-65"

	PQSignatureSuffix = ".mldsa.sig"

	pqSignatureContext = "reelbolt-runner-manifest-v1"
)

var (
	ReleaseMLDSAKeyHex  = ""
	ReleaseRequireMLDSA = ""
)

type PQKey struct {
	ID     string
	Public *mldsa.PublicKey
}

type PQKeySet []PQKey

func ParsePQPublicKey(spec string) (PQKey, error) {
	spec = strings.TrimSpace(spec)
	if spec == "" {
		return PQKey{}, errors.New("empty key")
	}
	id := ""
	if i := strings.Index(spec, ":"); i >= 0 {
		id, spec = strings.TrimSpace(spec[:i]), strings.TrimSpace(spec[i+1:])
	}
	raw, err := hex.DecodeString(spec)
	if err != nil {
		raw, err = base64.StdEncoding.DecodeString(spec)
	}
	if err != nil {
		return PQKey{}, fmt.Errorf("not hex or base64: %w", err)
	}
	pub, err := mldsa.NewPublicKey(mldsa.MLDSA65(), raw)
	if err != nil {
		return PQKey{}, fmt.Errorf("not an ML-DSA-65 public key: %w", err)
	}
	return PQKey{ID: id, Public: pub}, nil
}

func TrustedPQKeys() (PQKeySet, error) {
	if strings.TrimSpace(ReleaseMLDSAKeyHex) == "" {
		return nil, nil
	}
	key, err := ParsePQPublicKey(ReleaseMLDSAKeyHex)
	if err != nil {
		return nil, fmt.Errorf("update: the compiled-in ML-DSA key is unusable: %w", err)
	}
	if key.ID == "" {
		key.ID = "release-mldsa"
	}
	return PQKeySet{key}, nil
}

func GenerateMLDSAKey() (*mldsa.PrivateKey, error) {
	return mldsa.GenerateKey(mldsa.MLDSA65())
}

func ParseMLDSAPrivateKey(s string) (*mldsa.PrivateKey, error) {
	s = strings.TrimSpace(s)
	raw, err := hex.DecodeString(s)
	if err != nil {
		raw, err = base64.StdEncoding.DecodeString(s)
	}
	if err != nil {
		return nil, fmt.Errorf("the ML-DSA private key is neither hex nor base64: %w", err)
	}
	return mldsa.NewPrivateKey(mldsa.MLDSA65(), raw)
}

func LoadMLDSAPrivateKey(path, envName string) (*mldsa.PrivateKey, error) {
	var raw string
	switch {
	case strings.TrimSpace(envName) != "":
		raw = os.Getenv(envName)
		if strings.TrimSpace(raw) == "" {
			return nil, fmt.Errorf("$%s is empty: the ML-DSA signing key is not configured", envName)
		}
	case strings.TrimSpace(path) != "":
		b, err := os.ReadFile(path)
		if err != nil {
			return nil, fmt.Errorf("read the ML-DSA key: %w", err)
		}
		raw = string(b)
	default:
		return nil, errors.New("no ML-DSA key: pass -mldsa-key-env (preferred) or -mldsa-key-file")
	}
	return ParseMLDSAPrivateKey(raw)
}

func SignManifestMLDSA(raw []byte, priv *mldsa.PrivateKey) ([]byte, error) {
	return priv.Sign(rand.Reader, signedMessage(raw), &mldsa.Options{Context: pqSignatureContext})
}

func EncodePQSignature(sig []byte) string {
	return AlgMLDSA65 + ":" + base64.StdEncoding.EncodeToString(sig) + "\n"
}

func decodePQSignature(file []byte) ([]byte, error) {
	if len(file) > MaxSignatureBytes*2 {
		return nil, fmt.Errorf("%w: the signature file is %d bytes", ErrPQSignature, len(file))
	}
	alg, body, found := strings.Cut(strings.TrimSpace(string(file)), ":")
	if !found || alg != AlgMLDSA65 {
		return nil, fmt.Errorf("%w: %q", ErrPQAlgorithm, alg)
	}
	sig, err := base64.StdEncoding.DecodeString(strings.TrimSpace(body))
	if err != nil || len(sig) != mldsa.MLDSA65SignatureSize {
		return nil, fmt.Errorf("%w: malformed signature", ErrPQSignature)
	}
	return sig, nil
}

func VerifyPQSignature(raw, pqFile []byte, keys PQKeySet) error { return verifyPQ(raw, pqFile, keys) }

func verifyPQ(raw, pqFile []byte, keys PQKeySet) error {
	sig, err := decodePQSignature(pqFile)
	if err != nil {
		return err
	}
	for _, key := range keys {
		if mldsa.Verify(key.Public, signedMessage(raw), sig, &mldsa.Options{Context: pqSignatureContext}) == nil {
			return nil
		}
	}
	return fmt.Errorf("%w (%d trusted key(s) tried)", ErrPQSignature, len(keys))
}

func VerifyManifestDual(raw, sig, pqSig []byte, keys KeySet, pqKeys PQKeySet, requirePQ bool) (*Manifest, error) {
	m, err := VerifyManifest(raw, sig, keys)
	if err != nil {
		return nil, err
	}
	if len(pqKeys) == 0 {
		return m, nil
	}
	if len(pqSig) == 0 {
		if requirePQ {
			return nil, ErrPQSignatureMissing
		}
		return m, nil
	}
	if err := verifyPQ(raw, pqSig, pqKeys); err != nil {
		return nil, err
	}
	return m, nil
}
