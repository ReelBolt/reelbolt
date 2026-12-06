package payload

import (
	"bytes"
	"errors"
	"os"
	"path/filepath"
	"strings"
	"testing"

	"github.com/ReelBolt/reelbolt/cli/internal/exitcode"
)

func codeOf(err error) string {
	var e *exitcode.Error
	if errors.As(err, &e) {
		return e.Code
	}
	return ""
}

func newRepo(t *testing.T) (repo, root string) {
	t.Helper()
	repo, err := filepath.EvalSymlinks(t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	if err := os.Mkdir(filepath.Join(repo, ".git"), 0o755); err != nil {
		t.Fatal(err)
	}
	root = filepath.Join(repo, "payloads")
	if err := os.MkdirAll(filepath.Join(root, "sub"), 0o755); err != nil {
		t.Fatal(err)
	}
	return repo, root
}

func write(t *testing.T, path, body string) {
	t.Helper()
	if err := os.WriteFile(path, []byte(body), 0o644); err != nil {
		t.Fatal(err)
	}
}

func TestResolveReadsRegularFile(t *testing.T) {
	_, root := newRepo(t)
	write(t, filepath.Join(root, "sub", "a.json"), `{"a":1}`)
	got, err := Resolve(root, "sub/a.json")
	if err != nil || string(got) != `{"a":1}` {
		t.Fatalf("got %q, %v", got, err)
	}
}

func TestResolveRefusals(t *testing.T) {
	repo, root := newRepo(t)
	outside := filepath.Join(repo, "secret.json")
	write(t, outside, "{}")
	write(t, filepath.Join(root, "real.json"), "{}")
	if err := os.Symlink(outside, filepath.Join(root, "link.json")); err != nil {
		t.Fatal(err)
	}
	if err := os.Symlink(filepath.Join(root, "sub"), filepath.Join(root, "dirlink")); err != nil {
		t.Fatal(err)
	}
	write(t, filepath.Join(root, "sub", "in.json"), "{}")
	if err := os.MkdirAll(filepath.Join(root, ".ssh"), 0o755); err != nil {
		t.Fatal(err)
	}
	write(t, filepath.Join(root, ".ssh", "id"), "{}")
	if err := os.MkdirAll(filepath.Join(root, ".config", "gcloud"), 0o755); err != nil {
		t.Fatal(err)
	}
	write(t, filepath.Join(root, ".config", "gcloud", "c.json"), "{}")
	write(t, filepath.Join(root, ".npmrc"), "x")
	big := bytes.Repeat([]byte("x"), 2048)
	if err := os.WriteFile(filepath.Join(root, "big.json"), big, 0o644); err != nil {
		t.Fatal(err)
	}

	cases := []struct {
		name, rel, code string
	}{
		{"absolute", outside, CodeAbsolute},
		{"dotdot", "../secret.json", CodeOutsideRoot},
		{"dotdot inside", "sub/../../secret.json", CodeOutsideRoot},
		{"symlink file", "link.json", CodeSymlink},
		{"symlink dir component", "dirlink/in.json", CodeSymlink},
		{"directory", "sub", CodeNotRegular},
		{"ssh", ".ssh/id", CodeCredential},
		{"gcloud", ".config/gcloud/c.json", CodeCredential},
		{"npmrc", ".npmrc", CodeCredential},
		{"missing", "nope.json", CodeNotFound},
		{"empty", "", CodeOutsideRoot},
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			got, err := Resolve(root, tc.rel)
			if codeOf(err) != tc.code {
				t.Fatalf("code %q, err %v", codeOf(err), err)
			}
			if got != nil {
				t.Fatal("contents returned with a refusal")
			}
			if strings.Contains(err.Error(), "secret") {
				t.Fatalf("error leaks path: %v", err)
			}
		})
	}

	t.Run("oversized hard cap and route limit", func(t *testing.T) {
		if _, err := ResolveLimit(root, "big.json", 1024); codeOf(err) != CodeTooLarge {
			t.Fatalf("got %v", err)
		}
		if _, err := ResolveLimit(root, "big.json", 4096); err != nil {
			t.Fatal(err)
		}
	})
}

func TestCredentialDirsFromEnvironment(t *testing.T) {
	_, root := newRepo(t)
	data := filepath.Join(root, "plugindata")
	if err := os.Mkdir(data, 0o755); err != nil {
		t.Fatal(err)
	}
	write(t, filepath.Join(data, "token.json"), "{}")
	t.Setenv("CLAUDE_PLUGIN_DATA", data)
	if _, err := Resolve(root, "plugindata/token.json"); codeOf(err) != CodeCredential {
		t.Fatalf("got %v", err)
	}
}

func TestConfigDirOverrideIsADeniedCredentialStore(t *testing.T) {
	_, root := newRepo(t)
	data := filepath.Join(root, "cfgdir")
	if err := os.Mkdir(data, 0o755); err != nil {
		t.Fatal(err)
	}
	write(t, filepath.Join(data, "credentials.json"), "{}")
	t.Setenv("REELBOLT_CONFIG_DIR", data)
	if _, err := Resolve(root, "cfgdir/credentials.json"); codeOf(err) != CodeCredential {
		t.Fatalf("got %v", err)
	}
}

func TestReadStdinCap(t *testing.T) {
	if got, err := ReadStdin(strings.NewReader("{}"), 10); err != nil || string(got) != "{}" {
		t.Fatalf("got %q %v", got, err)
	}
	if _, err := ReadStdin(strings.NewReader(strings.Repeat("x", 11)), 10); codeOf(err) != CodeTooLarge {
		t.Fatalf("got %v", err)
	}
}

func TestExpandArg(t *testing.T) {
	_, root := newRepo(t)
	write(t, filepath.Join(root, "a.json"), `{"k":true}`)
	cases := []struct {
		name, in   string
		structured bool
		want, code string
	}{
		{"plain", "hello", false, "hello", ""},
		{"literal at", "@@hello", false, "@hello", ""},
		{"literal at structured", "@@x", true, "@x", ""},
		{"path structured", "@a.json", true, `{"k":true}`, ""},
		{"scalar refused", "@a.json", false, "", CodeScalarRefused},
		{"absolute refused", "@/etc/passwd", true, "", CodeAbsolute},
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			got, err := ExpandArg(root, tc.in, tc.structured)
			if codeOf(err) != tc.code || got != tc.want {
				t.Fatalf("got %q, %v", got, err)
			}
		})
	}
}

func TestResolveRootInsideRepo(t *testing.T) {
	repo, root := newRepo(t)
	sub := filepath.Join(repo, "work")
	if err := os.Mkdir(sub, 0o755); err != nil {
		t.Fatal(err)
	}
	if got, err := resolveRoot(root, sub); err != nil || got != root {
		t.Fatalf("got %q %v", got, err)
	}
	other, err := filepath.EvalSymlinks(t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	if _, err := resolveRoot(other, sub); codeOf(err) != CodeRootOutside {
		t.Fatalf("got %v", err)
	}
	noRepo, err := filepath.EvalSymlinks(t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	if _, err := resolveRoot(noRepo, noRepo); codeOf(err) != CodeRootOutside {
		t.Fatalf("got %v", err)
	}
}
