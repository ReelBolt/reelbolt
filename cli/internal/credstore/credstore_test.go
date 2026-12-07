package credstore

import (
	"errors"
	"net/url"
	"os"
	"path/filepath"
	"runtime"
	"strings"
	"testing"

	"github.com/ReelBolt/reelbolt/cli/internal/exitcode"
)

type fakeKeyring struct {
	values     map[string]string
	failSet    bool
	failDelete bool
}

func (m *fakeKeyring) Get(service, user string) (string, error) {
	value, ok := m.values[service+"|"+user]
	if !ok {
		return "", errors.New("not found")
	}
	return value, nil
}

func (m *fakeKeyring) Set(service, user, value string) error {
	if m.failSet {
		return errors.New("no keyring")
	}
	m.values[service+"|"+user] = value
	return nil
}

func (m *fakeKeyring) Delete(service, user string) error {
	if m.failDelete {
		return errors.New("locked")
	}
	delete(m.values, service+"|"+user)
	return nil
}

func fileStore(t *testing.T) *Store {
	t.Helper()
	return New(Options{Dir: filepath.Join(t.TempDir(), "reelbolt"), NoKeyring: true})
}

func record(origin, token string) Record {
	return Record{Server: origin, Method: MethodOAuth, AccessToken: token, RefreshToken: "refresh-" + token, Scope: "projects.read files.read"}
}

func TestFileStoreRoundTripWithStrictModes(t *testing.T) {
	store := fileStore(t)
	where, err := store.Save(record("https://a.example", "one"))
	if err != nil || where != store.FilePath() {
		t.Fatalf("save: %q %v", where, err)
	}
	if runtime.GOOS != "windows" {
		info, _ := os.Stat(store.FilePath())
		dir, _ := os.Stat(filepath.Dir(store.FilePath()))
		if info.Mode().Perm() != 0o600 || dir.Mode().Perm() != 0o700 {
			t.Fatalf("modes file %v dir %v", info.Mode().Perm(), dir.Mode().Perm())
		}
	}
	loaded, _, err := store.Load("https://a.example")
	if err != nil || loaded.AccessToken != "one" || loaded.ClientID != ClientID {
		t.Fatalf("load: %+v %v", loaded, err)
	}
}

func TestOriginsNeverShareARecord(t *testing.T) {
	store := fileStore(t)
	_, _ = store.Save(record("https://a.example", "one"))
	_, _ = store.Save(record("https://b.example", "two"))
	if _, _, err := store.Load("https://c.example"); !errors.Is(err, ErrNotFound) {
		t.Fatalf("other origin: %v", err)
	}
	a, _, _ := store.Load("https://a.example")
	b, _, _ := store.Load("https://b.example")
	if a.AccessToken != "one" || b.AccessToken != "two" {
		t.Fatalf("records crossed: %q %q", a.AccessToken, b.AccessToken)
	}
	if err := store.Delete("https://a.example"); err != nil {
		t.Fatal(err)
	}
	if _, _, err := store.Load("https://a.example"); !errors.Is(err, ErrNotFound) {
		t.Fatalf("deleted: %v", err)
	}
	if _, _, err := store.Load("https://b.example"); err != nil {
		t.Fatalf("sibling lost: %v", err)
	}
}

func TestRecordForAnotherOriginIsRefusedOnRead(t *testing.T) {
	store := fileStore(t)
	_, _ = store.Save(record("https://a.example", "one"))
	raw, _ := os.ReadFile(store.FilePath())
	swapped := []byte(strings.Replace(string(raw), `"server":"https://a.example"`, `"server":"https://evil.example"`, 1))
	if err := os.WriteFile(store.FilePath(), swapped, 0o600); err != nil {
		t.Fatal(err)
	}
	_, _, err := store.Load("https://a.example")
	if exitcode.CodeOf(err) != "credential_origin_mismatch" {
		t.Fatalf("got %v", err)
	}
}

func TestFileStoreRefusesLooseSymlinkedPaths(t *testing.T) {
	if runtime.GOOS == "windows" {
		t.Skip("unix permission semantics")
	}
	t.Run("loose file mode", func(t *testing.T) {
		store := fileStore(t)
		_, _ = store.Save(record("https://a.example", "one"))
		_ = os.Chmod(store.FilePath(), 0o644)
		if _, _, err := store.Load("https://a.example"); exitcode.CodeOf(err) != "credential_store_unsafe" {
			t.Fatalf("got %v", err)
		}
	})
	t.Run("loose directory mode", func(t *testing.T) {
		store := fileStore(t)
		_, _ = store.Save(record("https://a.example", "one"))
		_ = os.Chmod(filepath.Dir(store.FilePath()), 0o755)
		if _, _, err := store.Load("https://a.example"); exitcode.CodeOf(err) != "credential_store_unsafe" {
			t.Fatalf("got %v", err)
		}
	})
	t.Run("symlinked file", func(t *testing.T) {
		store := fileStore(t)
		_ = os.MkdirAll(filepath.Dir(store.FilePath()), 0o700)
		target := filepath.Join(t.TempDir(), "elsewhere")
		_ = os.WriteFile(target, []byte("{}"), 0o600)
		if err := os.Symlink(target, store.FilePath()); err != nil {
			t.Skip(err)
		}
		if _, err := store.Save(record("https://a.example", "one")); exitcode.CodeOf(err) != "credential_store_unsafe" {
			t.Fatalf("save through symlink: %v", err)
		}
		if _, _, err := store.Load("https://a.example"); exitcode.CodeOf(err) != "credential_store_unsafe" {
			t.Fatalf("load through symlink: %v", err)
		}
	})
	t.Run("symlinked directory", func(t *testing.T) {
		base := t.TempDir()
		real := filepath.Join(base, "real")
		_ = os.Mkdir(real, 0o700)
		link := filepath.Join(base, "link")
		if err := os.Symlink(real, link); err != nil {
			t.Skip(err)
		}
		store := New(Options{Dir: link, NoKeyring: true})
		if _, err := store.Save(record("https://a.example", "one")); exitcode.CodeOf(err) != "credential_store_unsafe" {
			t.Fatalf("got %v", err)
		}
	})
}

func TestKeyringFirstThenFileFallback(t *testing.T) {
	ring := &fakeKeyring{values: map[string]string{}}
	dir := filepath.Join(t.TempDir(), "reelbolt")
	store := New(Options{Dir: dir, Keyring: ring})
	where, err := store.Save(record("https://a.example", "one"))
	if err != nil || where != "the OS keyring" {
		t.Fatalf("keyring save: %q %v", where, err)
	}
	if _, err := os.Stat(store.FilePath()); !errors.Is(err, os.ErrNotExist) {
		t.Fatalf("file written beside the keyring: %v", err)
	}
	loaded, source, err := store.Load("https://a.example")
	if err != nil || loaded.AccessToken != "one" || source != "the OS keyring" {
		t.Fatalf("keyring load: %+v %q %v", loaded, source, err)
	}
	ring.failSet = true
	where, err = store.Save(record("https://b.example", "two"))
	if err != nil || where != store.FilePath() {
		t.Fatalf("fallback save: %q %v", where, err)
	}
}

func TestNoKeyringForcesTheFile(t *testing.T) {
	ring := &fakeKeyring{values: map[string]string{}}
	store := New(Options{Dir: filepath.Join(t.TempDir(), "reelbolt"), Keyring: ring, NoKeyring: true})
	where, _ := store.Save(record("https://a.example", "one"))
	if where != store.FilePath() || len(ring.values) != 0 {
		t.Fatalf("where %q keyring %v", where, ring.values)
	}
}

func TestOriginNormalises(t *testing.T) {
	parsed, _ := url.Parse("HTTPS://Example.COM/base/")
	if got := Origin(parsed); got != "https://example.com/base" {
		t.Fatalf("got %q", got)
	}
}

func TestKeyringDeleteFailureIsReportedAfterTheFileRecordIsGone(t *testing.T) {
	ring := &fakeKeyring{values: map[string]string{}}
	store := New(Options{Dir: filepath.Join(t.TempDir(), "reelbolt"), Keyring: ring})
	_, _ = store.Save(record("https://a.example", "one"))
	ring.failDelete = true
	if err := store.Delete("https://a.example"); exitcode.CodeOf(err) != "credential_keyring_delete" {
		t.Fatalf("got %v", err)
	}
}

func TestSuccessfulKeyringSaveWipesTheOldFileRecord(t *testing.T) {
	ring := &fakeKeyring{values: map[string]string{}, failSet: true}
	store := New(Options{Dir: filepath.Join(t.TempDir(), "reelbolt"), Keyring: ring})
	_, _ = store.Save(record("https://a.example", "one"))
	ring.failSet = false
	_, _ = store.Save(record("https://a.example", "two"))
	if raw, _ := os.ReadFile(store.FilePath()); strings.Contains(string(raw), "one") {
		t.Fatalf("plaintext record survived: %s", raw)
	}
}
