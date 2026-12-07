package payload

import (
	"errors"
	"testing"
)

func TestUnicodeFoldsAreDenied(t *testing.T) {
	denied := []string{".\u017fsh", ".ENV", ".En\u0056.local", ".GNUPG", ".Pypirc", ".AZURE"}
	for _, name := range denied {
		if !isCredentialName(name) {
			t.Fatalf("%q not denied", name)
		}
	}
	for _, name := range []string{"env", "environment.json", ".enx", "ssh"} {
		if isCredentialName(name) {
			t.Fatalf("%q wrongly denied", name)
		}
	}
	if !credentialPathDenied([]string{".config", "\u212a", ".Config", "GH"}) {
		t.Fatal("sequence not denied")
	}
}

func TestTrimVerbatim(t *testing.T) {
	cases := map[string]string{
		`\\?\C:\a\b`:          `C:\a\b`,
		`\\?\UNC\srv\share\a`: `\\srv\share\a`,
		`C:\plain`:            `C:\plain`,
	}
	for in, want := range cases {
		if got := trimVerbatim(in); got != want {
			t.Fatalf("%q: got %q want %q", in, got, want)
		}
	}
}

func TestExpandLongPathFailsClosed(t *testing.T) {
	failing := func(string) (string, error) { return "", errors.New("boom") }
	if _, err := expandLongPath(`\\?\C:\PROGRA~1\x`, failing); !errors.Is(err, errLongPath) {
		t.Fatalf("got %v", err)
	}
	empty := func(string) (string, error) { return "", nil }
	if _, err := expandLongPath(`C:\x`, empty); !errors.Is(err, errLongPath) {
		t.Fatalf("got %v", err)
	}
	var seen string
	ok := func(p string) (string, error) { seen = p; return `C:\Program Files\x`, nil }
	got, err := expandLongPath(`\\?\UNC\srv\s\x`, ok)
	if err != nil || seen != `\\srv\s\x` || got != `C:\Program Files\x` {
		t.Fatalf("got %q %q %v", got, seen, err)
	}
}
