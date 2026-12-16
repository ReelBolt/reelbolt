package identity

import (
	"errors"

	"github.com/zalando/go-keyring"
)

var ErrNoSecret = errors.New("identity: no secret stored")

const (
	TranscriptionKeyUser     = "transcription-api-key"
	TranscriptionKeyHostUser = "transcription-api-key-host"
)

type SecretStore struct {
	ring ring
}

func NewSecretStore() *SecretStore { return &SecretStore{ring: osRing{}} }

func newSecretStoreWithRing(r ring) *SecretStore { return &SecretStore{ring: r} }

func (s *SecretStore) Set(user, secret string) error {
	return s.ring.Set(ServiceName, user, secret)
}

func (s *SecretStore) Get(user string) (string, error) {
	v, err := s.ring.Get(ServiceName, user)
	if errors.Is(err, keyring.ErrNotFound) {
		return "", ErrNoSecret
	}
	return v, err
}

func (s *SecretStore) Delete(user string) error {
	err := s.ring.Delete(ServiceName, user)
	if errors.Is(err, keyring.ErrNotFound) {
		return nil
	}
	return err
}

func AIKeyUser(capability string) string { return "ai-" + capability + "-api-key" }

func AIKeyHostUser(capability string) string { return "ai-" + capability + "-api-key-host" }
