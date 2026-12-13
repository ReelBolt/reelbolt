package engine

import (
	"context"
	"crypto/sha256"
	"encoding/base64"
	"encoding/hex"
	"encoding/json"
	"fmt"
	"net"
	"net/http"
	"net/http/httptest"
	"os"
	"os/exec"
	"os/signal"
	"path/filepath"
	"runtime"
	"strings"
	"syscall"
	"testing"
	"time"

	"github.com/ReelBolt/reelbolt/cli/internal/exitcode"
)

const fakeToken = "tok-secret-123"

func TestMain(m *testing.M) {
	if mode := os.Getenv("FAKE_ENGINE_MODE"); mode != "" {
		runFakeEngine(mode)
		return
	}
	os.Exit(m.Run())
}

func runFakeEngine(mode string) {
	root := os.Args[3]
	switch mode {
	case "crash":
		fmt.Fprintln(os.Stderr, "boom: cannot open database")
		os.Exit(1)
	case "foreign":
		listener, _ := net.Listen("tcp", "127.0.0.1:0")
		foreign, _ := json.Marshal(Handshake{URL: "http://" + listener.Addr().String(), Token: fakeToken, PID: os.Getppid()})
		os.MkdirAll(StateDir(root), 0o700)
		os.WriteFile(HandshakePath(root), foreign, 0o600)
		time.Sleep(time.Minute)
		return
	case "silent":
		fmt.Fprintln(os.Stderr, "warming up")
		pending, _ := json.Marshal(Handshake{URL: "http://127.0.0.1:1", Token: fakeToken, PID: os.Getpid()})
		os.MkdirAll(StateDir(root), 0o700)
		os.WriteFile(HandshakePath(root), pending, 0o600)
		fmt.Fprintln(os.Stderr, "debug token="+fakeToken)
		fmt.Fprintln(os.Stderr, "connecting with "+fakeToken+" now")
		time.Sleep(time.Minute)
		return
	}
	listener, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		os.Exit(2)
	}
	handshake := Handshake{URL: "http://" + listener.Addr().String(), Token: fakeToken, PID: os.Getpid()}
	encoded, _ := json.Marshal(handshake)
	os.MkdirAll(StateDir(root), 0o700)
	os.WriteFile(HandshakePath(root), encoded, 0o600)
	fmt.Println(string(encoded))
	if mode == "stubborn" {
		signal.Ignore(syscall.SIGTERM)
	}
	http.Serve(listener, http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		w.Header().Set(IdentityHeader, Answer(fakeToken, r.Header.Get(ChallengeHeader)))
		w.Write([]byte("{}"))
	}))
}

func newRoot(t *testing.T) string {
	t.Helper()
	return t.TempDir()
}

func writeHandshake(t *testing.T, root string, handshake Handshake, mode os.FileMode) {
	t.Helper()
	if err := os.MkdirAll(StateDir(root), 0o700); err != nil {
		t.Fatal(err)
	}
	encoded, _ := json.Marshal(handshake)
	if err := os.WriteFile(HandshakePath(root), encoded, mode); err != nil {
		t.Fatal(err)
	}
	os.Chmod(HandshakePath(root), mode)
}

func liveListener(t *testing.T) string {
	t.Helper()
	listener, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { listener.Close() })
	return "http://" + listener.Addr().String()
}

func deadPID(t *testing.T) int {
	t.Helper()
	cmd := exec.Command(os.Args[0], "-test.run=^$")
	if err := cmd.Run(); err != nil {
		t.Fatal(err)
	}
	return cmd.Process.Pid
}

type fakeClock struct{ now time.Time }

func (c *fakeClock) Now() time.Time        { return c.now }
func (c *fakeClock) Sleep(d time.Duration) { c.now = c.now.Add(d) }

func fakeOptions(root string) (Options, *fakeClock) {
	clock := &fakeClock{now: time.Unix(0, 0)}
	return Options{Root: root, EnginePath: os.Args[0], Now: clock.Now, Sleep: func(time.Duration) { clock.Sleep(100 * time.Millisecond); time.Sleep(20 * time.Millisecond) }}, clock
}

func code(err error) string { return exitcode.CodeOf(err) }

func TestRunningEngineIsReused(t *testing.T) {
	root := newRoot(t)
	writeHandshake(t, root, Handshake{URL: liveListener(t), Token: "t", PID: os.Getpid()}, 0o600)
	got, err := Ensure(Options{Root: root, EnginePath: "/does/not/exist"})
	if err != nil || got.Token != "t" {
		t.Fatalf("%+v %v", got, err)
	}
}

func TestStaleHandshakeIsNotRunning(t *testing.T) {
	root := newRoot(t)
	writeHandshake(t, root, Handshake{URL: liveListener(t), Token: "t", PID: deadPID(t)}, 0o600)
	if _, running, err := Running(root); err != nil || running {
		t.Fatalf("dead pid: running=%v err=%v", running, err)
	}
	closed := Handshake{URL: "http://127.0.0.1:1", Token: "t", PID: os.Getpid()}
	writeHandshake(t, root, closed, 0o600)
	if _, running, err := Running(root); err != nil || running {
		t.Fatalf("refused: running=%v err=%v", running, err)
	}
}

func TestInsecureHandshakeModeIsRefused(t *testing.T) {
	if runtime.GOOS == "windows" {
		t.Skip("POSIX modes")
	}
	root := newRoot(t)
	writeHandshake(t, root, Handshake{URL: liveListener(t), Token: "t", PID: os.Getpid()}, 0o644)
	if _, err := Read(root); code(err) != "ENGINE_HANDSHAKE_INSECURE" {
		t.Fatalf("err %v", err)
	}
}

func TestInvalidHandshakesAreRefused(t *testing.T) {
	cases := map[string]Handshake{
		"non loopback": {URL: "http://example.com:8080", Token: "t", PID: 1},
		"empty token":  {URL: "http://127.0.0.1:9", Token: "", PID: 1},
		"not a url":    {URL: "nope", Token: "t", PID: 1},
	}
	for name, handshake := range cases {
		t.Run(name, func(t *testing.T) {
			root := newRoot(t)
			writeHandshake(t, root, handshake, 0o600)
			if _, err := Read(root); code(err) != "ENGINE_HANDSHAKE_INVALID" {
				t.Fatalf("err %v", err)
			}
		})
	}
}

func TestStartLaunchesTheEngineAndReadsTheHandshake(t *testing.T) {
	t.Setenv("FAKE_ENGINE_MODE", "ok")
	root := newRoot(t)
	options, _ := fakeOptions(root)
	handshake, err := Ensure(options)
	if err != nil {
		t.Fatal(err)
	}
	if handshake.Token != fakeToken || !Alive(handshake) {
		t.Fatalf("%+v", handshake)
	}
	reused, running, err := Running(root)
	if err != nil || !running || reused.PID != handshake.PID {
		t.Fatalf("not reusable: %+v %v %v", reused, running, err)
	}
	stopped, err := Stop(context.Background(), root, time.Sleep)
	if err != nil || !stopped {
		t.Fatalf("stop %v %v", stopped, err)
	}
	if _, err := os.Stat(HandshakePath(root)); !os.IsNotExist(err) {
		t.Fatal("handshake file left behind")
	}
}

func TestStartTimeoutReportsStderrTailWithoutTheToken(t *testing.T) {
	t.Setenv("FAKE_ENGINE_MODE", "silent")
	root := newRoot(t)
	options, clock := fakeOptions(root)
	_, err := Start(options)
	if code(err) != "ENGINE_NOT_STARTED" || exitcode.From(err) != exitcode.Unavailable {
		t.Fatalf("err %v", err)
	}
	if !strings.Contains(err.Error(), "warming up") || strings.Contains(err.Error(), fakeToken) {
		t.Fatalf("message %q", err.Error())
	}
	elapsed := clock.now.Sub(time.Unix(0, 0))
	if elapsed < StartTimeout || elapsed > StartTimeout+time.Second {
		t.Fatalf("gave up after %s on the injected clock", elapsed)
	}
	if !strings.Contains(err.Error(), "[redacted]") {
		t.Fatalf("expected the token value to be redacted: %q", err.Error())
	}
}

func TestStartReportsACrashedEngine(t *testing.T) {
	t.Setenv("FAKE_ENGINE_MODE", "crash")
	options, _ := fakeOptions(newRoot(t))
	_, err := Start(options)
	if code(err) != "ENGINE_NOT_STARTED" || !strings.Contains(err.Error(), "boom") {
		t.Fatalf("err %v", err)
	}
}

func TestLocateOrder(t *testing.T) {
	dir := t.TempDir()
	configured := filepath.Join(dir, "configured")
	onPath := filepath.Join(dir, "onpath")
	bundled := filepath.Join(dir, "bundled")
	for _, path := range []string{configured, onPath, bundled} {
		os.WriteFile(path, []byte("x"), 0o700)
	}
	look := func(string) (string, error) { return onPath, nil }
	none := func(string) (string, error) { return "", os.ErrNotExist }
	bundles := func() []string { return []string{filepath.Join(dir, "missing"), bundled} }
	cases := []struct {
		name    string
		options Options
		want    string
		code    string
	}{
		{"configured wins", Options{EnginePath: configured, LookPath: look, Bundled: bundles}, configured, ""},
		{"configured missing", Options{EnginePath: filepath.Join(dir, "gone"), LookPath: look, Bundled: bundles}, "", "ENGINE_NOT_FOUND"},
		{"path next", Options{LookPath: look, Bundled: bundles}, onPath, ""},
		{"bundled last", Options{LookPath: none, Bundled: bundles}, bundled, ""},
		{"nothing", Options{LookPath: none, Bundled: func() []string { return nil }}, "", "ENGINE_NOT_FOUND"},
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			got, err := Locate(tc.options)
			if got != tc.want || (tc.code == "" && err != nil) || (tc.code != "" && code(err) != tc.code) {
				t.Fatalf("got %q err %v", got, err)
			}
		})
	}
}

func TestBundledCandidatesPerOS(t *testing.T) {
	getenv := func(name string) string { return map[string]string{"LOCALAPPDATA": `C:\L`}[name] }
	for _, goos := range []string{"darwin", "windows", "linux"} {
		if len(BundledCandidates(goos, getenv)) == 0 {
			t.Fatalf("%s has no candidates", goos)
		}
	}
	if len(BundledCandidates("windows", func(string) string { return "" })) != 0 {
		t.Fatal("windows without env must return nothing")
	}
}

func TestRedactedTailDropsTokenLines(t *testing.T) {
	got := RedactedTail("a\n{\"token\":\"x\"}\nb", 100)
	if got != "a\nb" {
		t.Fatalf("%q", got)
	}
}

func TestRedactedTailNormalisesWindowsLineEndings(t *testing.T) {
	got := RedactedTail("a\r\n{\"token\":\"x\"}\r\nb\r\n", 100)
	if got != "a\nb" {
		t.Fatalf("%q", got)
	}
}

func TestTailNormalisesWindowsLineEndings(t *testing.T) {
	root := newRoot(t)
	os.Mkdir(StateDir(root), 0o700)
	os.WriteFile(LogPath(root), []byte("one\r\ntwo\r\nthree\r\n"), 0o600)
	got, err := Tail(root, 2)
	if err != nil || got != "two\nthree" {
		t.Fatalf("%q %v", got, err)
	}
}

func TestStartIsRefusedWhenTheLogIsALink(t *testing.T) {
	if runtime.GOOS == "windows" {
		t.Skip("POSIX links")
	}
	t.Setenv("FAKE_ENGINE_MODE", "ok")
	root := newRoot(t)
	if err := os.Mkdir(StateDir(root), 0o700); err != nil {
		t.Fatal(err)
	}
	victim := filepath.Join(t.TempDir(), "victim")
	os.WriteFile(victim, []byte("keep"), 0o600)
	if err := os.Symlink(victim, LogPath(root)); err != nil {
		t.Fatal(err)
	}
	options, _ := fakeOptions(root)
	if _, err := Start(options); code(err) != "ENGINE_STATE_INSECURE" {
		t.Fatalf("err %v", err)
	}
	if data, _ := os.ReadFile(victim); string(data) != "keep" {
		t.Fatal("the link target was written")
	}
}

func TestHandshakeLinkAndDirectoryProblemsAreRefused(t *testing.T) {
	if runtime.GOOS == "windows" {
		t.Skip("POSIX links and modes")
	}
	t.Run("linked handshake file", func(t *testing.T) {
		root := newRoot(t)
		os.Mkdir(StateDir(root), 0o700)
		real := filepath.Join(t.TempDir(), "real.json")
		encoded, _ := json.Marshal(Handshake{URL: liveListener(t), Token: "t", PID: os.Getpid()})
		os.WriteFile(real, encoded, 0o600)
		os.Symlink(real, HandshakePath(root))
		if _, err := Read(root); code(err) != "ENGINE_HANDSHAKE_INSECURE" {
			t.Fatalf("err %v", err)
		}
	})
	t.Run("linked state directory", func(t *testing.T) {
		root := newRoot(t)
		other := t.TempDir()
		os.Symlink(other, StateDir(root))
		if _, err := Read(root); code(err) != "ENGINE_STATE_INSECURE" {
			t.Fatalf("err %v", err)
		}
	})
	t.Run("wide state directory", func(t *testing.T) {
		root := newRoot(t)
		os.Mkdir(StateDir(root), 0o755)
		os.Chmod(StateDir(root), 0o755)
		if _, err := Read(root); code(err) != "ENGINE_STATE_INSECURE" {
			t.Fatalf("err %v", err)
		}
		options, _ := fakeOptions(root)
		if _, err := Start(options); code(err) != "ENGINE_STATE_INSECURE" {
			t.Fatalf("start err %v", err)
		}
	})
}

func TestStartCreatesAPrivateStateDirectory(t *testing.T) {
	if runtime.GOOS == "windows" {
		t.Skip("POSIX modes")
	}
	t.Setenv("FAKE_ENGINE_MODE", "ok")
	root := newRoot(t)
	options, _ := fakeOptions(root)
	if _, err := Start(options); err != nil {
		t.Fatal(err)
	}
	defer Stop(context.Background(), root, time.Sleep)
	dir, _ := os.Stat(StateDir(root))
	log, _ := os.Stat(LogPath(root))
	if dir.Mode().Perm() != 0o700 || log.Mode().Perm() != 0o600 {
		t.Fatalf("modes %v %v", dir.Mode().Perm(), log.Mode().Perm())
	}
}

func TestInsecureHandshakeSurfacesWithoutWaiting(t *testing.T) {
	if runtime.GOOS == "windows" {
		t.Skip("POSIX modes")
	}
	t.Setenv("FAKE_ENGINE_MODE", "silent")
	root := newRoot(t)
	options, clock := fakeOptions(root)
	go func() {
		for i := 0; i < 200; i++ {
			if _, err := os.Stat(LogPath(root)); err == nil {
				writeHandshake(t, root, Handshake{URL: liveListener(t), Token: "t", PID: os.Getpid()}, 0o644)
				return
			}
			time.Sleep(5 * time.Millisecond)
		}
	}()
	_, err := Start(options)
	if code(err) != "ENGINE_HANDSHAKE_INSECURE" {
		t.Fatalf("err %v", err)
	}
	if clock.now.Sub(time.Unix(0, 0)) >= StartTimeout {
		t.Fatal("waited out the whole timeout")
	}
}

func TestHandshakeWithNonLoopbackHttpsIsRefused(t *testing.T) {
	root := newRoot(t)
	writeHandshake(t, root, Handshake{URL: "https://example.com", Token: "t", PID: 1}, 0o600)
	if _, err := Read(root); code(err) != "ENGINE_HANDSHAKE_INVALID" {
		t.Fatalf("err %v", err)
	}
}

func serveIdentity(t *testing.T, handler http.HandlerFunc) Handshake {
	t.Helper()
	server := httptest.NewServer(handler)
	t.Cleanup(server.Close)
	return Handshake{URL: server.URL, Token: "t"}
}

func TestConfirmAcceptsOnlyTheHMACOfTheFreshNonce(t *testing.T) {
	var nonces []string
	good := serveIdentity(t, func(w http.ResponseWriter, r *http.Request) {
		nonce := r.Header.Get(ChallengeHeader)
		nonces = append(nonces, nonce)
		w.Header().Set(IdentityHeader, Answer("t", nonce))
		w.Header().Set(VersionHeader, "1.2.3")
	})
	version, err := Identify(context.Background(), good)
	if err != nil || version != "1.2.3" {
		t.Fatalf("version %q err %v", version, err)
	}
	if err := Confirm(context.Background(), good); err != nil {
		t.Fatal(err)
	}
	if len(nonces) != 2 || nonces[0] == nonces[1] {
		t.Fatalf("a nonce was reused: %v", nonces)
	}
	raw, err := base64.RawURLEncoding.DecodeString(nonces[0])
	if err != nil || len(raw) != 32 {
		t.Fatalf("nonce %q is not 32 random bytes in base64url", nonces[0])
	}

	refused := map[string]http.HandlerFunc{
		"missing header": func(w http.ResponseWriter, _ *http.Request) {},
		"wrong hmac": func(w http.ResponseWriter, r *http.Request) {
			w.Header().Set(IdentityHeader, Answer("other", r.Header.Get(ChallengeHeader)))
		},
		"plain sha256 of the token": func(w http.ResponseWriter, _ *http.Request) {
			sum := sha256.Sum256([]byte("t"))
			w.Header().Set(IdentityHeader, hex.EncodeToString(sum[:]))
		},
		"fixed value": func(w http.ResponseWriter, _ *http.Request) { w.Header().Set(IdentityHeader, "1") },
		"hmac of another message": func(w http.ResponseWriter, _ *http.Request) {
			w.Header().Set(IdentityHeader, Answer("t", "something else"))
		},
	}
	for name, handler := range refused {
		t.Run(name, func(t *testing.T) {
			if err := Confirm(context.Background(), serveIdentity(t, handler)); code(err) != "ENGINE_IDENTITY_UNCONFIRMED" {
				t.Fatalf("err %v", err)
			}
		})
	}

	t.Run("replayed answer to an old nonce", func(t *testing.T) {
		var recorded string
		handshake := serveIdentity(t, func(w http.ResponseWriter, r *http.Request) {
			if recorded == "" {
				recorded = Answer("t", r.Header.Get(ChallengeHeader))
			}
			w.Header().Set(IdentityHeader, recorded)
		})
		if err := Confirm(context.Background(), handshake); err != nil {
			t.Fatalf("first answer is genuine: %v", err)
		}
		if err := Confirm(context.Background(), handshake); code(err) != "ENGINE_IDENTITY_UNCONFIRMED" {
			t.Fatalf("replay accepted: %v", err)
		}
	})

	t.Run("version header is optional", func(t *testing.T) {
		handshake := serveIdentity(t, func(w http.ResponseWriter, r *http.Request) {
			w.Header().Set(IdentityHeader, Answer("t", r.Header.Get(ChallengeHeader)))
		})
		if version, err := Identify(context.Background(), handshake); err != nil || version != "" {
			t.Fatalf("%q %v", version, err)
		}
	})
}

func TestStopKeepsTheHandshakeWhenTheLiveProcessIsNotTheEngine(t *testing.T) {
	plain := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, _ *http.Request) { w.Write([]byte("{}")) }))
	defer plain.Close()
	root := newRoot(t)
	writeHandshake(t, root, Handshake{URL: plain.URL, Token: "t", PID: os.Getpid()}, 0o600)
	stopped, err := Stop(context.Background(), root, func(time.Duration) {})
	if code(err) != "ENGINE_STOP_FAILED" || stopped {
		t.Fatalf("stopped=%v err=%v", stopped, err)
	}
	if _, err := os.Stat(HandshakePath(root)); err != nil {
		t.Fatal("the handshake of a live process was deleted")
	}
}

func TestStopRemovesTheHandshakeOfADeadEngine(t *testing.T) {
	root := newRoot(t)
	writeHandshake(t, root, Handshake{URL: "http://127.0.0.1:1", Token: "t", PID: deadPID(t)}, 0o600)
	stopped, err := Stop(context.Background(), root, func(time.Duration) {})
	if err != nil || stopped {
		t.Fatalf("stopped=%v err=%v", stopped, err)
	}
	if _, err := os.Stat(HandshakePath(root)); !os.IsNotExist(err) {
		t.Fatal("stale handshake kept")
	}
}

func TestStartRefusesAHandshakeFromAnotherProcess(t *testing.T) {
	if runtime.GOOS == "windows" {
		t.Skip("POSIX signals")
	}
	t.Setenv("FAKE_ENGINE_MODE", "foreign")
	root := newRoot(t)
	options, _ := fakeOptions(root)
	_, err := Start(options)
	if code(err) != "ENGINE_IDENTITY_UNCONFIRMED" {
		t.Fatalf("err %v", err)
	}
}

func TestLocalhostNameIsNotAcceptedInAHandshake(t *testing.T) {
	root := newRoot(t)
	writeHandshake(t, root, Handshake{URL: "http://localhost:9", Token: "t", PID: 1}, 0o600)
	if _, err := Read(root); code(err) != "ENGINE_HANDSHAKE_INVALID" {
		t.Fatalf("err %v", err)
	}
}

func TestStopReportsAnEngineThatStaysAlive(t *testing.T) {
	if runtime.GOOS == "windows" {
		t.Skip("POSIX signals")
	}
	t.Setenv("FAKE_ENGINE_MODE", "stubborn")
	root := newRoot(t)
	options, _ := fakeOptions(root)
	handshake, err := Ensure(options)
	if err != nil {
		t.Fatal(err)
	}
	defer func() {
		if process, err := os.FindProcess(handshake.PID); err == nil {
			process.Kill()
		}
	}()
	_, err = Stop(context.Background(), root, func(time.Duration) {})
	if code(err) != "ENGINE_STOP_FAILED" {
		t.Fatalf("err %v", err)
	}
	if _, statErr := os.Stat(HandshakePath(root)); statErr != nil {
		t.Fatal("a live engine lost its handshake file")
	}
}

func TestTailRedactsTheTokenByValue(t *testing.T) {
	root := newRoot(t)
	os.Mkdir(StateDir(root), 0o700)
	writeHandshake(t, root, Handshake{URL: liveListener(t), Token: "s3cr3t-value", PID: os.Getpid()}, 0o600)
	os.WriteFile(LogPath(root), []byte("connecting with s3cr3t-value now\nplain\n"), 0o600)
	got, err := Tail(root, 10)
	if err != nil || strings.Contains(got, "s3cr3t-value") || !strings.Contains(got, "plain") {
		t.Fatalf("%q %v", got, err)
	}
}
