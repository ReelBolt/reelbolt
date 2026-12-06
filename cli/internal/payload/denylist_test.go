package payload

import (
	"os"
	"path/filepath"
	"testing"
)

func TestCredentialDenylistEntriesAndCaseVariants(t *testing.T) {
	_, root := newRepo(t)
	paths := []string{
		".git/config", ".GIT/config", ".env", ".Env.local", ".env.production",
		".git-credentials", ".gnupg/key", ".GnuPG/key", ".config/gh/hosts.yml", ".config/GH/hosts.yml",
		".Config/Gcloud/c.json", ".pypirc", ".azure/token", ".SSH/id", ".AWS/credentials",
		".kube/config", ".docker/config.json", ".netrc", ".NPMRC", "sub/.ssh/id", "sub/.Env.local",
	}
	for _, rel := range paths {
		full := filepath.Join(root, filepath.FromSlash(rel))
		if err := os.MkdirAll(filepath.Dir(full), 0o755); err != nil {
			t.Fatal(err)
		}
		write(t, full, "{}")
		if _, err := Resolve(root, rel); codeOf(err) != CodeCredential {
			t.Fatalf("%s: got %v", rel, err)
		}
	}
	write(t, filepath.Join(root, "environment.json"), "{}")
	if _, err := Resolve(root, "environment.json"); err != nil {
		t.Fatalf("plain file refused: %v", err)
	}
}

func TestCredentialPathDeniedOnResolvedPath(t *testing.T) {
	denied := [][]string{
		{"C:", "Users", "x", ".SSH", "id"},
		{"C:", "Users", "x", ".Config", "GH", "hosts"},
		{"repo", ".GIT", "config"},
		{"repo", ".Env.local"},
	}
	for _, c := range denied {
		if !credentialPathDenied(c) {
			t.Fatalf("%v not denied", c)
		}
	}
	if credentialPathDenied([]string{"repo", ".config", "other", "gh"}) {
		t.Fatal("unrelated path denied")
	}
}

func TestRootInsideDeniedDirectoryRefused(t *testing.T) {
	_, root := newRepo(t)
	denied := filepath.Join(root, ".ssh")
	if err := os.MkdirAll(denied, 0o755); err != nil {
		t.Fatal(err)
	}
	write(t, filepath.Join(denied, "a.json"), "{}")
	if _, err := Resolve(denied, "a.json"); codeOf(err) != CodeCredential {
		t.Fatalf("got %v", err)
	}
}
