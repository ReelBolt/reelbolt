package credstore

import (
	"encoding/json"
	"errors"
	"fmt"
	"path/filepath"
	"time"

	"github.com/zalando/go-keyring"

	"github.com/ReelBolt/reelbolt/cli/internal/exitcode"
)

var ErrNotFound = errors.New("no stored credential")

type Keyring interface {
	Get(service, user string) (string, error)
	Set(service, user, value string) error
	Delete(service, user string) error
}

type systemKeyring struct{}

func (systemKeyring) Get(service, user string) (string, error) {
	return keyring.Get(service, user)
}

func (systemKeyring) Set(service, user, value string) error {
	return keyring.Set(service, user, value)
}

func (systemKeyring) Delete(service, user string) error {
	return keyring.Delete(service, user)
}

type Options struct {
	Dir       string
	NoKeyring bool
	Keyring   Keyring
	Now       func() time.Time
}

type Store struct {
	dir       string
	keyring   Keyring
	noKeyring bool
	now       func() time.Time
}

func New(options Options) *Store {
	store := &Store{dir: options.Dir, keyring: options.Keyring, noKeyring: options.NoKeyring, now: options.Now}
	if store.keyring == nil {
		store.keyring = systemKeyring{}
	}
	if store.now == nil {
		store.now = time.Now
	}
	return store
}

func (s *Store) FilePath() string {
	return filepath.Join(s.dir, "credentials.json")
}

func keyringUser(origin, clientID string) string {
	return origin + " " + clientID
}

func (s *Store) Load(origin string) (Record, string, error) {
	if !s.noKeyring {
		raw, err := s.keyring.Get(keyringService, keyringUser(origin, ClientID))
		if err == nil {
			var record Record
			if json.Unmarshal([]byte(raw), &record) == nil {
				if err := validate(record, origin); err != nil {
					return Record{}, "", err
				}
				return record, "the OS keyring", nil
			}
		}
	}
	record, err := s.loadFile(origin)
	if err != nil {
		return Record{}, "", err
	}
	return record, s.FilePath(), nil
}

func (s *Store) Save(record Record) (string, error) {
	record.ClientID = ClientID
	record.StoredAt = s.now().UTC()
	if !s.noKeyring {
		encoded, err := json.Marshal(record)
		if err != nil {
			return "", exitcode.Wrap(exitcode.Unexpected, "credential_encode", err)
		}
		if s.keyring.Set(keyringService, keyringUser(record.Server, record.ClientID), string(encoded)) == nil {
			_ = s.removeFileRecord(record.Server)
			return "the OS keyring", nil
		}
	}
	if err := s.saveFile(record); err != nil {
		return "", err
	}
	return s.FilePath(), nil
}

func isMissing(err error) bool {
	return errors.Is(err, keyring.ErrNotFound)
}

func (s *Store) Delete(origin string) error {
	var keyringErr error
	if !s.noKeyring {
		if err := s.keyring.Delete(keyringService, keyringUser(origin, ClientID)); err != nil && !isMissing(err) {
			keyringErr = exitcode.New(exitcode.Unexpected, "credential_keyring_delete", "the OS keyring refused to delete the stored credential; remove it with your keyring tool")
		}
	}
	if err := s.removeFileRecord(origin); err != nil {
		return err
	}
	return keyringErr
}

func validate(record Record, origin string) error {
	if record.Server != origin {
		return exitcode.New(exitcode.Auth, "credential_origin_mismatch",
			fmt.Sprintf("the stored credential belongs to %s, not %s; run reelbolt auth login", record.Server, origin))
	}
	return nil
}
