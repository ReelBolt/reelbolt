package update

import (
	"archive/tar"
	"bytes"
	"compress/gzip"
	"context"
	"crypto/ed25519"
	"crypto/rand"
	"encoding/json"
	"errors"
	"fmt"
	"net/http"
	"net/http/httptest"
	"net/url"
	"os"
	"path/filepath"
	"runtime"
	"strings"
	"testing"
)

func TestReleaseManifestURLIsTheChannelTag(t *testing.T) {
	// Given a host stamped with the GitHub release root
	h := &Host{ReleaseBase: GitHubReleaseBase, Channel: "beta", BaseURL: "https://downloads.reelbolt.ai/runner"}
	// When the manifest URL is built
	got, err := h.ManifestURL()
	// Then it is the channel release tag
	if err != nil {
		t.Fatal(err)
	}
	want := "https://github.com/ReelBolt/reelbolt/releases/download/runner-update-beta/manifest.json"
	if got != want {
		t.Fatalf("got %s, want %s", got, want)
	}
}

func TestReleaseURLAllowlist(t *testing.T) {
	h := &Host{ReleaseBase: GitHubReleaseBase}
	allowed := []string{
		"https://github.com/ReelBolt/reelbolt/releases/download/runner/v1.4.2/reelbolt-runner-1.4.2-linux-amd64.tar.gz",
		"https://github.com:443/ReelBolt/reelbolt/releases/download/runner-update-stable/manifest.json",
		"http://127.0.0.1:8080/ReelBolt/reelbolt/releases/download/runner-update-stable/manifest.json",
	}
	refused := []string{
		"http://github.com/ReelBolt/reelbolt/releases/download/x/a.msi",
		"https://github.com:8443/ReelBolt/reelbolt/releases/download/x/a.msi",
		"https://user:pw@github.com/ReelBolt/reelbolt/releases/download/x/a.msi",
		"https://github.com/Other/reelbolt/releases/download/x/a.msi",
		"https://github.com/ReelBolt/reelbolt/releases/download/",
		"https://github.com/ReelBolt/reelbolt/releases/download/x/../../../Other/a.msi",
		"https://github.com/ReelBolt/reelbolt/releases/download/x//a.msi",
		"https://github.com/ReelBolt/reelbolt/releases/download/x/a.msi?y=1",
		"https://github.com/ReelBolt/reelbolt/releases/download/x/a%2Fb.msi",
		"https://evil.example/ReelBolt/reelbolt/releases/download/x/a.msi",
		"https://github.com.evil.example/ReelBolt/reelbolt/releases/download/x/a.msi",
		"https://downloads.reelbolt.ai/runner/x/a.msi",
	}
	for _, raw := range allowed {
		u, _ := url.Parse(raw)
		if err := h.checkURL(u); err != nil {
			t.Errorf("refused %s: %v", raw, err)
		}
	}
	for _, raw := range refused {
		u, _ := url.Parse(raw)
		if err := h.checkURL(u); !errors.Is(err, ErrHostNotAllowed) {
			t.Errorf("accepted %s (%v)", raw, err)
		}
	}
}

func TestReleaseRedirectPolicy(t *testing.T) {
	h := &Host{ReleaseBase: GitHubReleaseBase}
	ok := []string{
		"https://objects.githubusercontent.com/github-production-release-asset/1/2",
		"https://release-assets.githubusercontent.com/x",
		"https://github.com/ReelBolt/reelbolt/releases/download/x/y",
	}
	bad := []string{
		"http://objects.githubusercontent.com/x",
		"https://githubusercontent.com.evil.example/x",
		"https://evil.example/x",
		"https://u:p@objects.githubusercontent.com/x",
		"ftp://objects.githubusercontent.com/x",
	}
	for _, raw := range ok {
		req, _ := http.NewRequestWithContext(context.Background(), http.MethodGet, raw, nil)
		if err := h.checkRedirect(req, make([]*http.Request, 1)); err != nil {
			t.Errorf("refused redirect to %s: %v", raw, err)
		}
	}
	for _, raw := range bad {
		req, _ := http.NewRequestWithContext(context.Background(), http.MethodGet, raw, nil)
		if err := h.checkRedirect(req, make([]*http.Request, 1)); err == nil {
			t.Errorf("followed redirect to %s", raw)
		}
	}
	req, _ := http.NewRequestWithContext(context.Background(), http.MethodGet, ok[0], nil)
	if err := h.checkRedirect(req, make([]*http.Request, maxReleaseRedirects)); !errors.Is(err, ErrTooManyRedirects) {
		t.Fatalf("redirect count unbounded: %v", err)
	}
}

func TestReleaseClientRefusesARedirectOffGitHub(t *testing.T) {
	// Given a manifest redirect off GitHub
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		http.Redirect(w, r, "https://evil.example/manifest.json", http.StatusFound)
	}))
	defer srv.Close()
	h := &Host{ReleaseBase: srv.URL + "/ReelBolt/reelbolt/releases/download", HTTPClient: srv.Client()}
	// When the manifest is fetched
	_, err := h.get(context.Background(), srv.URL+"/ReelBolt/reelbolt/releases/download/runner-update-stable/manifest.json", 1024)
	// Then the redirect is refused
	if !errors.Is(err, ErrHostNotAllowed) {
		t.Fatalf("got %v", err)
	}
}

func TestUnstampedHostKeepsTheProductHost(t *testing.T) {
	h := &Host{Channel: "stable"}
	got, err := h.ManifestURL()
	if err != nil || got != "https://downloads.reelbolt.ai/runner/stable/manifest.json" {
		t.Fatalf("got %q, %v", got, err)
	}
	if h.client().CheckRedirect != nil {
		t.Fatal("an unstamped host changed its redirect policy")
	}
}

func TestDetectReleaseInstall(t *testing.T) {
	dir := t.TempDir()
	write := func(sub, marker string) string {
		d := filepath.Join(dir, sub)
		if err := os.MkdirAll(d, 0o755); err != nil {
			t.Fatal(err)
		}
		if marker != "" {
			if err := os.WriteFile(filepath.Join(d, BundleMarker), []byte(marker), 0o644); err != nil {
				t.Fatal(err)
			}
		}
		return filepath.Join(d, "reelbolt-runner")
	}
	cases := []struct {
		name, exe, goos, lad, appImage string
		want                           InstallKind
	}{
		{"msi", "/Users/u/AppData/Local/ReelBolt/Runner/reelbolt-runner.exe", OSWindows, "/Users/u/AppData/Local", "", KindMSI},
		{"msi case", "/users/U/appdata/local/reelbolt/runner/reelbolt-runner-desktop.exe", OSWindows, "/Users/u/AppData/Local", "", KindMSI},
		{"zip", "/Users/u/Downloads/runner/reelbolt-runner.exe", OSWindows, "/Users/u/AppData/Local", "", KindPortable},
		{"daemon", write("daemon", "daemon\n"), OSLinux, "", "", KindDaemonBundle},
		{"desktop", write("desktop", "desktop\n"), OSLinux, "", "", KindDesktopBundle},
		{"garbage marker", write("garbage", "other\n"), OSLinux, "", "", KindUnmarked},
		{"bare", write("bare", ""), OSLinux, "", "", KindUnmarked},
		{"deb", "/opt/reelbolt/runner/reelbolt-runner", OSLinux, "", "", KindPackageManaged},
		{"appimage", write("ai", "daemon\n"), OSLinux, "", "/tmp/x.AppImage", KindAppImage},
	}
	for _, c := range cases {
		if got := DetectReleaseInstall(c.exe, c.goos, c.lad, c.appImage).Kind; got != c.want {
			t.Errorf("%s: got %s, want %s", c.name, got, c.want)
		}
	}
}

func TestNonSelfUpdatingKindsAreOnlyNotified(t *testing.T) {
	for _, k := range []InstallKind{KindPackageManaged, KindAppImage, KindPortable, KindUnmarked} {
		if k.SelfUpdating() || k.Format() != "" {
			t.Errorf("%s would replace itself", k)
		}
		if !strings.Contains(k.notice("1.2.3"), "does not update itself") {
			t.Errorf("%s: unclear notice %q", k, k.notice("1.2.3"))
		}
	}
}

func TestExactFormatHasNoFallback(t *testing.T) {
	m := &Manifest{Version: "2.0.0", RolloutPercent: 100, Artifacts: []Artifact{
		{OS: OSLinux, Arch: runtime.GOARCH, Format: FormatTarGz},
	}}
	d, err := Decide(Platform{GOOS: OSLinux, GOARCH: runtime.GOARCH, Version: "1.0.0", Formats: []string{FormatDaemonBundle}, ExactFormat: true}, m)
	if err != nil || d.Action != ActionRefuseNoArtifact {
		t.Fatalf("got %s, %v", d.Action, err)
	}
}

type tarEntry struct {
	name, link string
	typ        byte
	body       string
	mode       int64
}

func makeTarGz(t *testing.T, entries []tarEntry) string {
	t.Helper()
	var buf bytes.Buffer
	gz := gzip.NewWriter(&buf)
	tw := tar.NewWriter(gz)
	for _, e := range entries {
		mode := e.mode
		if mode == 0 {
			mode = 0o644
		}
		h := &tar.Header{Name: e.name, Typeflag: e.typ, Linkname: e.link, Mode: mode, Size: int64(len(e.body))}
		if e.typ != tar.TypeReg {
			h.Size = 0
		}
		if err := tw.WriteHeader(h); err != nil {
			t.Fatal(err)
		}
		if e.typ == tar.TypeReg {
			if _, err := tw.Write([]byte(e.body)); err != nil {
				t.Fatal(err)
			}
		}
	}
	if err := tw.Close(); err != nil {
		t.Fatal(err)
	}
	if err := gz.Close(); err != nil {
		t.Fatal(err)
	}
	p := filepath.Join(t.TempDir(), "bundle.tar.gz")
	if err := os.WriteFile(p, buf.Bytes(), 0o600); err != nil {
		t.Fatal(err)
	}
	return p
}

func reg(name, body string) tarEntry { return tarEntry{name: name, typ: tar.TypeReg, body: body} }
func dir(name string) tarEntry       { return tarEntry{name: name, typ: tar.TypeDir, mode: 0o755} }

func TestExtractBundleRefusesAttacks(t *testing.T) {
	cases := map[string][]tarEntry{
		"absolute":          {dir("b/"), reg("/etc/passwd", "x")},
		"dotdot":            {dir("b/"), reg("b/../../evil", "x")},
		"two tops":          {dir("b/"), reg("b/a", "x"), reg("c/a", "x")},
		"file at top":       {reg("loose", "x")},
		"abs link":          {dir("b/"), {name: "b/l", typ: tar.TypeSymlink, link: "/etc"}},
		"escaping link":     {dir("b/"), {name: "b/l", typ: tar.TypeSymlink, link: "../../etc"}},
		"write below link":  {dir("b/"), {name: "b/l", typ: tar.TypeSymlink, link: "sub"}, dir("b/sub/"), reg("b/l/x", "x")},
		"chained escape":    {dir("b/"), dir("b/x/"), dir("b/x/y/"), {name: "b/x/y/s", typ: tar.TypeSymlink, link: "../.."}, {name: "b/t", typ: tar.TypeSymlink, link: "x/y/s/.."}},
		"link loop":         {dir("b/"), {name: "b/p", typ: tar.TypeSymlink, link: "q/z"}, {name: "b/q", typ: tar.TypeSymlink, link: "p/z"}},
		"hardlink":          {dir("b/"), reg("b/a", "x"), {name: "b/h", typ: tar.TypeLink, link: "b/a"}},
		"char device":       {dir("b/"), {name: "b/dev", typ: tar.TypeChar}},
		"fifo":              {dir("b/"), {name: "b/fifo", typ: tar.TypeFifo}},
		"reserved name":     {dir("b/"), reg("b/"+bundlePrevDir+"/x", "x")},
		"backslash":         {dir("b/"), reg("b/..\\evil", "x")},
		"duplicate":         {dir("b/"), reg("b/a", "x"), reg("b/a", "y")},
		"empty":             {},
		"windows drive abs": {dir("b/"), reg("C:/evil", "x")},
	}
	for name, entries := range cases {
		t.Run(name, func(t *testing.T) {
			// Given a hostile archive
			archive := makeTarGz(t, entries)
			dest := filepath.Join(t.TempDir(), "out")
			// When it is extracted
			err := extractBundle(archive, dest, defaultBundleLimits)
			// Then it is refused
			if !errors.Is(err, ErrUnsafeArchive) {
				t.Fatalf("got %v", err)
			}
		})
	}
}

func TestExtractBundleEnforcesLimits(t *testing.T) {
	archive := makeTarGz(t, []tarEntry{dir("b/"), reg("b/a", "0123456789"), reg("b/c", "x")})
	if err := extractBundle(archive, filepath.Join(t.TempDir(), "o"), bundleLimits{entries: 2, bytes: 1 << 20}); !errors.Is(err, ErrUnsafeArchive) {
		t.Fatalf("entry limit: %v", err)
	}
	if err := extractBundle(archive, filepath.Join(t.TempDir(), "o"), bundleLimits{entries: 10, bytes: 5}); !errors.Is(err, ErrUnsafeArchive) {
		t.Fatalf("size limit: %v", err)
	}
}

func TestExtractBundleStripsTheTopFolder(t *testing.T) {
	archive := makeTarGz(t, []tarEntry{
		dir("b/"), {name: "b/run", typ: tar.TypeReg, body: "bin", mode: 0o755}, dir("b/ui/"), reg("b/ui/i.html", "h"),
		{name: "b/ui/link", typ: tar.TypeSymlink, link: "i.html"},
	})
	dest := filepath.Join(t.TempDir(), "o")
	if err := extractBundle(archive, dest, defaultBundleLimits); err != nil {
		t.Fatal(err)
	}
	info, err := os.Stat(filepath.Join(dest, "run"))
	if err != nil || (runtime.GOOS != "windows" && info.Mode().Perm() != 0o755) {
		t.Fatalf("run: %v %v", info, err)
	}
	if b, _ := os.ReadFile(filepath.Join(dest, "ui", "link")); string(b) != "h" {
		t.Fatalf("link reads %q", b)
	}
}

func bundleInstall(t *testing.T, marker string) string {
	t.Helper()
	root := t.TempDir()
	files := map[string]string{
		"reelbolt-runner": "old-bin", "ffmpeg": "old-ffmpeg", BundleMarker: marker + "\n",
		"user-notes.txt": "mine",
	}
	for n, b := range files {
		if err := os.WriteFile(filepath.Join(root, n), []byte(b), 0o755); err != nil {
			t.Fatal(err)
		}
	}
	return root
}

func readFile(t *testing.T, p string) string {
	t.Helper()
	b, err := os.ReadFile(p)
	if err != nil {
		return "<missing>"
	}
	return string(b)
}

func newBundleArchive(t *testing.T, marker string) string {
	return makeTarGz(t, []tarEntry{
		dir("reelbolt-runner-2.0.0-linux-amd64/"),
		{name: "reelbolt-runner-2.0.0-linux-amd64/reelbolt-runner", typ: tar.TypeReg, body: "new-bin", mode: 0o755},
		reg("reelbolt-runner-2.0.0-linux-amd64/ffmpeg", "new-ffmpeg"),
		reg("reelbolt-runner-2.0.0-linux-amd64/README.txt", "readme"),
		reg("reelbolt-runner-2.0.0-linux-amd64/"+BundleMarker, marker+"\n"),
	})
}

func TestBundleSwapAndRollback(t *testing.T) {
	// Given a daemon bundle install with a file the user put there
	root := bundleInstall(t, BundleMarkerDaemon)
	// When the new bundle is applied
	if err := applyBundle(root, newBundleArchive(t, BundleMarkerDaemon), KindDaemonBundle); err != nil {
		t.Fatal(err)
	}
	// Then only the archive's entries change
	for n, want := range map[string]string{"reelbolt-runner": "new-bin", "ffmpeg": "new-ffmpeg", "README.txt": "readme", "user-notes.txt": "mine"} {
		if got := readFile(t, filepath.Join(root, n)); got != want {
			t.Errorf("%s = %q, want %q", n, got, want)
		}
	}
	if _, err := os.Stat(filepath.Join(root, bundleNewDir)); !os.IsNotExist(err) {
		t.Errorf("the staging folder was left behind: %v", err)
	}
	// When the update is rolled back
	if err := rollbackBundle(root); err != nil {
		t.Fatal(err)
	}
	// Then the previous files are back and the added one is gone
	for n, want := range map[string]string{"reelbolt-runner": "old-bin", "ffmpeg": "old-ffmpeg", "README.txt": "<missing>", "user-notes.txt": "mine"} {
		if got := readFile(t, filepath.Join(root, n)); got != want {
			t.Errorf("after rollback %s = %q, want %q", n, got, want)
		}
	}
	if err := rollbackBundle(root); err == nil {
		t.Error("a second rollback found something to restore")
	}
}

func TestBundleSwapRestoresEverythingOnFailure(t *testing.T) {
	// Given a swap that fails on its third entry
	root := bundleInstall(t, BundleMarkerDaemon)
	calls := 0
	renameEntry = func(from, to string) error {
		calls++
		if calls == 3 {
			return errors.New("disk full")
		}
		return os.Rename(from, to)
	}
	defer func() { renameEntry = os.Rename }()
	// When the bundle is applied
	err := applyBundle(root, newBundleArchive(t, BundleMarkerDaemon), KindDaemonBundle)
	// Then it reports a rollback and every file is as it was
	if err == nil || !strings.Contains(err.Error(), "rolled back") {
		t.Fatalf("got %v", err)
	}
	entries, _ := os.ReadDir(root)
	if len(entries) != 4 {
		t.Errorf("root holds %d entries, want 4: %v", len(entries), entries)
	}
	for n, want := range map[string]string{"reelbolt-runner": "old-bin", "ffmpeg": "old-ffmpeg", BundleMarker: "daemon\n", "user-notes.txt": "mine"} {
		if got := readFile(t, filepath.Join(root, n)); got != want {
			t.Errorf("%s = %q, want %q", n, got, want)
		}
	}
}

func TestBundleOfTheOtherKindIsRefused(t *testing.T) {
	root := bundleInstall(t, BundleMarkerDaemon)
	err := applyBundle(root, newBundleArchive(t, BundleMarkerDesktop), KindDaemonBundle)
	if !errors.Is(err, ErrFormatMismatch) {
		t.Fatalf("got %v", err)
	}
	if got := readFile(t, filepath.Join(root, "reelbolt-runner")); got != "old-bin" {
		t.Fatalf("binary changed to %q", got)
	}
}

func TestAttemptGuardRetriesThenStops(t *testing.T) {
	// Given 2.0.0 failed to install from 1.0.0 once
	u := &Updater{StagingDir: t.TempDir(), Platform: Platform{Version: "1.0.0"}, Install: Install{Kind: KindMSI}}
	if err := u.recordAttempt("2.0.0"); err != nil {
		t.Fatal(err)
	}
	writeMSIResult(t, u, "1618")
	// When 2.0.0 is offered again
	// Then it is retried until the third attempt
	if d := u.guardAttempt(Decision{Action: ActionUpdate, Version: "2.0.0"}); d.Action != ActionUpdate {
		t.Fatalf("after one transient failure: %s", d.Action)
	}
	for range maxAttempts - 1 {
		if err := u.recordAttempt("2.0.0"); err != nil {
			t.Fatal(err)
		}
	}
	d := u.guardAttempt(Decision{Action: ActionUpdate, Version: "2.0.0"})
	if d.Action != ActionSkipAttempted || !strings.Contains(d.Reason, "3 times") || !strings.Contains(d.Reason, "1618") {
		t.Fatalf("got %s: %s", d.Action, d.Reason)
	}
	if u.AttemptStatus() == "" {
		t.Fatal("the status does not say why")
	}
	// And a newer release is still applied
	if d := u.guardAttempt(Decision{Action: ActionUpdate, Version: "2.0.1"}); d.Action != ActionUpdate {
		t.Fatalf("2.0.1: %s", d.Action)
	}
	// And a runner that came back on 2.0.0 is not held
	moved := &Updater{StagingDir: u.StagingDir, Platform: Platform{Version: "2.0.0"}, Install: Install{Kind: KindMSI}}
	if moved.AttemptStatus() != "" {
		t.Fatalf("status after success %q", moved.AttemptStatus())
	}
}

func writeMSIResult(t *testing.T, u *Updater, code string) {
	t.Helper()
	if err := os.WriteFile(filepath.Join(u.StagingDir, msiResultFile), []byte(code+"\r\n"), 0o600); err != nil {
		t.Fatal(err)
	}
}

func TestMSIExitCodesThatMustNotLoop(t *testing.T) {
	cases := map[string]string{"0": "reported success", "3010": "restart the computer", "1641": "restart the computer"}
	for code, want := range cases {
		u := &Updater{StagingDir: t.TempDir(), Platform: Platform{Version: "1.0.0"}, Install: Install{Kind: KindMSI}}
		if err := u.recordAttempt("2.0.0"); err != nil {
			t.Fatal(err)
		}
		writeMSIResult(t, u, code)
		d := u.guardAttempt(Decision{Action: ActionUpdate, Version: "2.0.0"})
		if d.Action != ActionSkipAttempted || !strings.Contains(d.Reason, want) {
			t.Errorf("%s: got %s: %s", code, d.Action, d.Reason)
		}
	}
}

func TestApplyLockIsExclusive(t *testing.T) {
	u := &Updater{StagingDir: t.TempDir()}
	unlock, err := u.lock()
	if err != nil {
		t.Fatal(err)
	}
	if _, err := u.lock(); !errors.Is(err, ErrUpdateInProgress) {
		t.Fatalf("second lock: %v", err)
	}
	unlock()
	again, err := u.lock()
	if err != nil {
		t.Fatalf("after unlock: %v", err)
	}
	again()
}

type releaseServer struct {
	srv   *httptest.Server
	base  string
	priv  ed25519.PrivateKey
	keys  KeySet
	files map[string][]byte
}

func newReleaseServer(t *testing.T) *releaseServer {
	t.Helper()
	pub, priv, err := ed25519.GenerateKey(rand.Reader)
	if err != nil {
		t.Fatal(err)
	}
	rs := &releaseServer{priv: priv, keys: KeySet{{ID: "t", Public: pub}}, files: map[string][]byte{}}
	rs.srv = httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		b, ok := rs.files[r.URL.Path]
		if !ok {
			http.NotFound(w, r)
			return
		}
		_, _ = w.Write(b)
	}))
	t.Cleanup(rs.srv.Close)
	rs.base = rs.srv.URL + "/ReelBolt/reelbolt/releases/download"
	return rs
}

const testManifestPath = "/ReelBolt/reelbolt/releases/download/runner-update-stable/manifest.json"

func (rs *releaseServer) publish(t *testing.T, version string, artifacts map[string][]byte) {
	t.Helper()
	m := Manifest{Version: version, Channel: "stable", RolloutPercent: 100}
	for key, body := range artifacts {
		parts := strings.Split(key, "/")
		p := fmt.Sprintf("/ReelBolt/reelbolt/releases/download/runner/v%s/%s-%s.bin", version, parts[2], parts[1])
		rs.files[p] = body
		m.Artifacts = append(m.Artifacts, Artifact{OS: parts[0], Arch: parts[1], Format: parts[2],
			URL: rs.srv.URL + p, SHA256: shaOf(body), Size: int64(len(body))})
	}
	raw, err := json.Marshal(m)
	if err != nil {
		t.Fatal(err)
	}
	rs.files[testManifestPath] = raw
	rs.files[testManifestPath+".sig"] = []byte(EncodeSignature(SignManifest(raw, rs.priv)))
}

func (rs *releaseServer) updater(t *testing.T, in Install, version string) *Updater {
	return &Updater{
		Host:       &Host{ReleaseBase: rs.base, Channel: "stable", HTTPClient: rs.srv.Client(), PQKeys: PQKeySet{}},
		Keys:       rs.keys,
		Platform:   Platform{GOOS: OSLinux, GOARCH: runtime.GOARCH, Version: version},
		Install:    in,
		StagingDir: t.TempDir(),
	}
}

func TestReleaseRunOnceAppliesTheBundleOnce(t *testing.T) {
	if runtime.GOOS != OSLinux {
		t.Skip("bundle installs are Linux")
	}
	// Given a daemon bundle on 1.0.0 and a published 2.0.0
	rs := newReleaseServer(t)
	archive, _ := os.ReadFile(newBundleArchive(t, BundleMarkerDaemon))
	rs.publish(t, "2.0.0", map[string][]byte{
		"linux/" + runtime.GOARCH + "/" + FormatDaemonBundle: archive,
		"linux/" + runtime.GOARCH + "/" + FormatTarGz:        []byte("single-binary"),
	})
	root := bundleInstall(t, BundleMarkerDaemon)
	u := rs.updater(t, Install{Kind: KindDaemonBundle, Root: root, Path: filepath.Join(root, "reelbolt-runner")}, "1.0.0")
	u.Relaunch = []string{filepath.Join(root, "reelbolt-runner"), "run", "--headless"}
	// When the updater runs
	out, err := u.RunOnce(context.Background())
	// Then the whole bundle is in place, not the single binary
	if err != nil || !out.Applied {
		t.Fatalf("got %+v, %v", out, err)
	}
	if got := readFile(t, filepath.Join(root, "reelbolt-runner")); got != "new-bin" {
		t.Fatalf("binary %q", got)
	}
	if len(out.Relaunch) != 3 || readFile(t, out.Relaunch[0]) != "new-bin" {
		t.Fatalf("relaunches %v", out.Relaunch)
	}
	// And a second run in the same process does nothing
	out, err = u.RunOnce(context.Background())
	if err != nil || out.Applied || out.Action != ActionUpToDate {
		t.Fatalf("second run: %+v, %v", out, err)
	}
	// And after a rollback by hand 2.0.0 is not applied again
	again := rs.updater(t, u.Install, "1.0.0")
	again.StagingDir = u.StagingDir
	if err := again.Rollback(); err != nil {
		t.Fatal(err)
	}
	out, err = again.RunOnce(context.Background())
	if err != nil || out.Applied || out.Action != ActionSkipAttempted {
		t.Fatalf("after rollback: %+v, %v", out, err)
	}
}

func TestReleaseRunOnceNotifiesAnUnmarkedInstall(t *testing.T) {
	// Given a bare binary and a single-binary payload
	rs := newReleaseServer(t)
	rs.publish(t, "2.0.0", map[string][]byte{"linux/" + runtime.GOARCH + "/" + FormatTarGz: []byte("single-binary")})
	root := t.TempDir()
	bin := writeFakeBinary(t, root, "reelbolt-runner", "old")
	u := rs.updater(t, Install{Kind: KindUnmarked, Root: root, Path: bin}, "1.0.0")
	// When the updater runs
	out, err := u.RunOnce(context.Background())
	// Then it only tells the user
	if err != nil || out.Applied || !out.NotifyOnly || !strings.Contains(out.Notify, "2.0.0") {
		t.Fatalf("got %+v, %v", out, err)
	}
	if got := readFile(t, bin); got != "old" {
		t.Fatalf("binary replaced with %q", got)
	}
}

func TestReleaseRunOnceRefusesATamperedManifest(t *testing.T) {
	rs := newReleaseServer(t)
	archive, _ := os.ReadFile(newBundleArchive(t, BundleMarkerDaemon))
	rs.publish(t, "2.0.0", map[string][]byte{"linux/" + runtime.GOARCH + "/" + FormatDaemonBundle: archive})
	rs.files[testManifestPath] = bytes.Replace(rs.files[testManifestPath], []byte(`"rolloutPercent":100`), []byte(`"rolloutPercent":99`), 1)
	root := bundleInstall(t, BundleMarkerDaemon)
	u := rs.updater(t, Install{Kind: KindDaemonBundle, Root: root}, "1.0.0")
	if _, err := u.RunOnce(context.Background()); !errors.Is(err, ErrSignature) {
		t.Fatalf("got %v", err)
	}
	if got := readFile(t, filepath.Join(root, "reelbolt-runner")); got != "old-bin" {
		t.Fatalf("binary %q", got)
	}
}
