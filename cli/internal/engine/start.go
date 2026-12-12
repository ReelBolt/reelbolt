package engine

import (
	"context"
	"errors"
	"fmt"
	"io"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"strings"
	"time"

	"github.com/ReelBolt/reelbolt/cli/internal/exitcode"
)

const (
	BinaryName     = "reelbolt-engine"
	StartTimeout   = 5 * time.Second
	pollInterval   = 50 * time.Millisecond
	stderrTailSize = 2048
)

type Options struct {
	Root       string
	EnginePath string
	LookPath   func(string) (string, error)
	Bundled    func() []string
	Timeout    time.Duration
	Now        func() time.Time
	Sleep      func(time.Duration)
}

func (o Options) withDefaults() Options {
	if o.LookPath == nil {
		o.LookPath = exec.LookPath
	}
	if o.Bundled == nil {
		o.Bundled = func() []string { return BundledCandidates(runtime.GOOS, os.Getenv) }
	}
	if o.Timeout == 0 {
		o.Timeout = StartTimeout
	}
	if o.Now == nil {
		o.Now = time.Now
	}
	if o.Sleep == nil {
		o.Sleep = time.Sleep
	}
	return o
}

func BundledCandidates(goos string, getenv func(string) string) []string {
	switch goos {
	case "darwin":
		return []string{"/Applications/ReelBolt.app/Contents/Resources/" + BinaryName}
	case "windows":
		var candidates []string
		for _, base := range []string{getenv("LOCALAPPDATA"), getenv("ProgramFiles")} {
			if base != "" {
				candidates = append(candidates, filepath.Join(base, "Programs", "ReelBolt", "resources", BinaryName+".exe"), filepath.Join(base, "ReelBolt", "resources", BinaryName+".exe"))
			}
		}
		return candidates
	default:
		return []string{"/opt/ReelBolt/resources/" + BinaryName, "/usr/lib/reelbolt/" + BinaryName}
	}
}

func Locate(options Options) (string, error) {
	options = options.withDefaults()
	if options.EnginePath != "" {
		if info, err := os.Stat(options.EnginePath); err == nil && !info.IsDir() {
			return options.EnginePath, nil
		}
		return "", exitcode.New(exitcode.Unavailable, "ENGINE_NOT_FOUND", "the engine configured for this target does not exist: "+options.EnginePath)
	}
	if found, err := options.LookPath(BinaryName); err == nil {
		return found, nil
	}
	for _, candidate := range options.Bundled() {
		if info, err := os.Stat(candidate); err == nil && !info.IsDir() {
			return candidate, nil
		}
	}
	return "", exitcode.New(exitcode.Unavailable, "ENGINE_NOT_FOUND", "reelbolt-engine was not found on PATH or in the desktop app; set engine in the target or install it")
}

func Ensure(options Options) (Handshake, error) {
	handshake, running, err := Running(options.Root)
	if err != nil {
		return Handshake{}, err
	}
	if running {
		return handshake, nil
	}
	return Start(options)
}

func Start(options Options) (Handshake, error) {
	options = options.withDefaults()
	path, err := Locate(options)
	if err != nil {
		return Handshake{}, err
	}
	logFile, err := openLogForAppend(options.Root)
	if err != nil {
		return Handshake{}, err
	}
	defer logFile.Close()
	offset, _ := logFile.Seek(0, io.SeekEnd)
	cmd := exec.Command(path, "serve", "--root", options.Root)
	cmd.Stdin = nil
	cmd.Stdout = logFile
	cmd.Stderr = logFile
	detach(cmd)
	if err := cmd.Start(); err != nil {
		return Handshake{}, exitcode.Wrap(exitcode.Unavailable, "ENGINE_NOT_STARTED", err)
	}
	exited := make(chan struct{})
	go func() {
		cmd.Wait()
		close(exited)
	}()
	deadline := options.Now().Add(options.Timeout)
	for {
		handshake, ok, err := freshHandshake(options.Root, cmd.Process.Pid)
		if err != nil {
			cmd.Process.Kill()
			return Handshake{}, err
		}
		if ok {
			return handshake, nil
		}
		select {
		case <-exited:
			if handshake, ok, err := freshHandshake(options.Root, cmd.Process.Pid); err == nil && ok {
				return handshake, nil
			}
			return Handshake{}, notStarted("the engine exited before it was ready", options.Root, offset)
		default:
		}
		if !options.Now().Before(deadline) {
			cmd.Process.Kill()
			return Handshake{}, notStarted(fmt.Sprintf("the engine was not ready after %s", options.Timeout), options.Root, offset)
		}
		options.Sleep(pollInterval)
	}
}

func freshHandshake(root string, childPID int) (Handshake, bool, error) {
	handshake, err := Read(root)
	if errors.Is(err, ErrNoHandshake) {
		return Handshake{}, false, nil
	}
	if err != nil {
		return Handshake{}, false, err
	}
	if !Alive(handshake) {
		return Handshake{}, false, nil
	}
	if handshake.PID != childPID {
		return Handshake{}, false, exitcode.New(exitcode.Unavailable, "ENGINE_IDENTITY_UNCONFIRMED", "the engine handshake does not belong to the engine that was just started; no token was sent")
	}
	return handshake, true, nil
}

func readLogFrom(root string, offset int64) string {
	data, err := readLog(root)
	if err != nil || int64(len(data)) < offset {
		return ""
	}
	return string(data[offset:])
}

func notStarted(reason, root string, offset int64) error {
	message := reason
	token := ""
	if handshake, err := Read(root); err == nil {
		token = handshake.Token
	}
	if tail := RedactedTail(readLogFrom(root, offset), stderrTailSize, token); tail != "" {
		message += "\n" + tail
	}
	return exitcode.New(exitcode.Unavailable, "ENGINE_NOT_STARTED", message)
}

func RedactedTail(text string, limit int, secrets ...string) string {
	for _, secret := range secrets {
		if secret != "" {
			text = strings.ReplaceAll(text, secret, "[redacted]")
		}
	}
	var kept []string
	for _, line := range splitLines(text) {
		if strings.Contains(strings.ToLower(line), "token") {
			continue
		}
		kept = append(kept, line)
	}
	joined := strings.TrimSpace(strings.Join(kept, "\n"))
	if len(joined) > limit {
		joined = joined[len(joined)-limit:]
	}
	return joined
}

func Stop(ctx context.Context, root string, sleep func(time.Duration)) (bool, error) {
	handshake, err := Read(root)
	if err != nil {
		if err == ErrNoHandshake {
			return false, nil
		}
		return false, err
	}
	if handshake.PID <= 0 || !processAlive(handshake.PID) {
		os.Remove(HandshakePath(root))
		return false, nil
	}
	if err := Confirm(ctx, handshake); err != nil {
		return false, exitcode.New(exitcode.Unavailable, "ENGINE_STOP_FAILED", "pid "+handshake.PIDString()+" is alive but did not identify as the engine; nothing was signalled and the handshake file was kept")
	}
	if err := terminate(handshake.PID); err != nil {
		return false, exitcode.Wrap(exitcode.Unavailable, "ENGINE_STOP_FAILED", err)
	}
	for waited := time.Duration(0); waited < StartTimeout && processAlive(handshake.PID); waited += pollInterval {
		sleep(pollInterval)
	}
	if processAlive(handshake.PID) {
		return false, exitcode.New(exitcode.Unavailable, "ENGINE_STOP_FAILED", "the engine did not stop; pid "+handshake.PIDString())
	}
	os.Remove(HandshakePath(root))
	return true, nil
}

func Tail(root string, lines int) (string, error) {
	data, err := readLog(root)
	if err != nil || len(data) == 0 {
		return "", err
	}
	token := ""
	if handshake, err := Read(root); err == nil {
		token = handshake.Token
	}
	all := splitLines(strings.TrimRight(string(data), "\r\n"))
	if lines > 0 && len(all) > lines {
		all = all[len(all)-lines:]
	}
	return RedactedTail(strings.Join(all, "\n"), 1<<20, token), nil
}

func splitLines(text string) []string {
	return strings.Split(strings.ReplaceAll(text, "\r\n", "\n"), "\n")
}
