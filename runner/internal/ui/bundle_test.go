package ui

import (
	"io/fs"
	"os"
	"path/filepath"
	"regexp"
	"strings"
	"testing"
)

var bundleHostAllowlist = map[string]string{
	"www.w3.org":             "XML and SVG namespace identifiers, never fetched",
	"github.com":             "license and source comments in bundled libraries",
	"nextjs.org":             "framework error text, shown not fetched",
	"react.dev":              "framework error text, shown not fetched",
	"reactflow.dev":          "library error text, shown not fetched",
	"mantine.dev":            "library error text, shown not fetched",
	"scripts.sil.org":        "font license text",
	"openfontlicense.org":    "font license text",
	"www.webmproject.org":    "codec name in media-support text",
	"aomediacodec.github.io": "codec name in media-support text",
	"www.adobe.com":          "XMP metadata namespace, never fetched",
}

var (
	hostPattern     = regexp.MustCompile(`https?://([A-Za-z0-9._-]+)`)
	htmlLinkPattern = regexp.MustCompile(`(?i)(?:href|action|src|formaction)\s*=\s*["']\s*(?:https?:)?//`)
	htmlRefresh     = regexp.MustCompile(`(?i)http-equiv\s*=\s*["']refresh["']`)
)

func foreignBundleFindings(name, content string) []string {
	var out []string
	if strings.HasSuffix(name, ".html") {
		if htmlLinkPattern.MatchString(content) {
			out = append(out, name+": absolute link, source or form action")
		}
		if htmlRefresh.MatchString(content) {
			out = append(out, name+": meta refresh")
		}
	}
	for _, m := range hostPattern.FindAllStringSubmatch(content, -1) {
		host := m[1]
		if _, ok := bundleHostAllowlist[host]; ok || len(host) <= 1 || host == "localhost" {
			continue
		}
		out = append(out, name+": host "+host)
	}
	return out
}

func TestForeignBundleFindingsDetects(t *testing.T) {
	cases := map[string]string{
		"a.html": `<a href="https://evil.test/x">x</a>`,
		"b.html": `<form action="//evil.test/p">`,
		"c.html": `<meta http-equiv="refresh" content="0;url=/x">`,
		"d.js":   `fetch("https://evil.test/api")`,
		"e.css":  `@import url(http://evil.test/s.css)`,
	}
	for name, content := range cases {
		if len(foreignBundleFindings(name, content)) == 0 {
			t.Errorf("%s not flagged", name)
		}
	}
	if got := foreignBundleFindings("ok.js", `xmlns="http://www.w3.org/2000/svg" https://react.dev/errors/1`); len(got) != 0 {
		t.Errorf("allowlisted hosts flagged: %v", got)
	}
}

func TestEditorBundleHasNoForeignOrigins(t *testing.T) {
	dir := os.Getenv("REELBOLT_EDITOR_BUNDLE")
	if dir == "" {
		dir = filepath.Join("..", "..", "..", "web", ".local-editor-out")
	}
	if st, err := os.Stat(dir); err != nil || !st.IsDir() {
		if os.Getenv("REELBOLT_EDITOR_BUNDLE_REQUIRED") != "" {
			t.Fatalf("the editor bundle is required but missing: %s", dir)
		}
		t.Skip("the editor bundle is not built; run npm run build:local-editor in web or set REELBOLT_EDITOR_BUNDLE")
	}
	var findings []string
	err := filepath.WalkDir(dir, func(p string, d fs.DirEntry, err error) error {
		if err != nil || d.IsDir() {
			return err
		}
		switch strings.ToLower(filepath.Ext(p)) {
		case ".html", ".js", ".css", ".json", ".txt", ".svg", ".map":
		default:
			return nil
		}
		raw, rerr := os.ReadFile(p)
		if rerr != nil {
			return rerr
		}
		rel, _ := filepath.Rel(dir, p)
		findings = append(findings, foreignBundleFindings(rel, string(raw))...)
		return nil
	})
	if err != nil {
		t.Fatal(err)
	}
	if len(findings) > 0 {
		t.Fatalf("foreign origins in the editor bundle:\n%s", strings.Join(findings, "\n"))
	}
}
