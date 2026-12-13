package update

import (
	"errors"
	"os"
	"path/filepath"
	"testing"

	"archive/tar"
)

func TestLinkChainIsResolvedAcrossCaseAndNormalisation(t *testing.T) {
	cases := map[string]map[string]string{
		"case": {
			foldKey("x/y/s"): "../..",
			foldKey("t"):     "X/Y/S/..",
		},
		"normalisation": {
			foldKey("x/café/s"): "../..",
			foldKey("t"):        "x/café/s/..",
		},
	}
	for name, links := range cases {
		t.Run(name, func(t *testing.T) {
			// Given a link that reaches another link only through a spelling variant
			// When the chain is resolved
			err := resolveLinkInside(foldKey("t"), links)
			// Then the escape through the variant is refused
			if !errors.Is(err, ErrUnsafeArchive) {
				t.Fatalf("got %v", err)
			}
		})
	}
}

func TestExtractBundleRefusesNamesThatCollideWhenFolded(t *testing.T) {
	cases := map[string][]tarEntry{
		"case":                {dir("b/"), reg("b/run", "1"), reg("b/RUN", "2")},
		"normalisation":       {dir("b/"), reg("b/café", "1"), reg("b/café", "2")},
		"parent folder case":  {dir("b/"), reg("b/ui/a", "1"), reg("b/UI/b", "2")},
		"file and parent dir": {dir("b/"), reg("b/Lib", "1"), reg("b/lib/x", "2")},
		"link and dir case":   {dir("b/"), {name: "b/l", typ: tar.TypeSymlink, link: "sub"}, dir("b/sub/"), reg("b/L/x", "x")},
	}
	for name, entries := range cases {
		t.Run(name, func(t *testing.T) {
			// Given two entries that are one file on a folding filesystem
			archive := makeTarGz(t, entries)
			// When the archive is extracted
			err := extractBundle(archive, filepath.Join(t.TempDir(), "out"), defaultBundleLimits)
			// Then it is refused
			if !errors.Is(err, ErrUnsafeArchive) {
				t.Fatalf("got %v", err)
			}
		})
	}
}

func TestExtractBundleAllowsARepeatedFolder(t *testing.T) {
	archive := makeTarGz(t, []tarEntry{dir("b/"), dir("b/ui/"), reg("b/ui/a", "1"), dir("b/ui/"), reg("b/ui/b", "2")})
	if err := extractBundle(archive, filepath.Join(t.TempDir(), "out"), defaultBundleLimits); err != nil {
		t.Fatal(err)
	}
}

func TestVerifyExtractedRefusesAnEscapingTree(t *testing.T) {
	// Given an extracted tree with a link to a folder outside it
	dest := t.TempDir()
	outside := t.TempDir()
	if err := os.Symlink(outside, filepath.Join(dest, "out")); err != nil {
		t.Fatal(err)
	}
	// When the tree is verified
	err := verifyExtracted(dest)
	// Then it is refused
	if !errors.Is(err, ErrUnsafeArchive) {
		t.Fatalf("got %v", err)
	}
	clean := t.TempDir()
	if err := os.WriteFile(filepath.Join(clean, "a"), []byte("x"), 0o600); err != nil {
		t.Fatal(err)
	}
	if err := os.Symlink("a", filepath.Join(clean, "l")); err != nil {
		t.Fatal(err)
	}
	if err := verifyExtracted(clean); err != nil {
		t.Fatalf("a contained tree: %v", err)
	}
}
