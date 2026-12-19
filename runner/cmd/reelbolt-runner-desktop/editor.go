package main

import (
	"context"
	"os"
	"os/exec"
	"sync"
	"time"

	"github.com/ReelBolt/reelbolt/runner/cmd/reelbolt-runner-desktop/lifecycle"
	"github.com/ReelBolt/reelbolt/runner/internal/ui"
)

type editorHost struct {
	engine   *ui.Engine
	launcher *ui.EditorLauncher
	report   func(error)

	mu    sync.Mutex
	child *exec.Cmd
}

func newEditorHost(engine *ui.Engine, report func(error)) *editorHost {
	return &editorHost{engine: engine, launcher: ui.NewEditorLauncher(engine), report: report}
}

func (e *editorHost) open() {
	go func() {
		ctx, cancel := context.WithTimeout(context.Background(), 30*time.Second)
		defer cancel()
		if err := e.launcher.Open(ctx, e.spawn); err != nil {
			e.report(err)
		}
	}()
}

func (e *editorHost) spawn(target string) error {
	self, err := os.Executable()
	if err != nil {
		return err
	}
	cmd := exec.Command(self, "-"+editorWindowFlag)
	stdin, err := cmd.StdinPipe()
	if err != nil {
		return err
	}
	cmd.Stderr = os.Stderr
	if err := cmd.Start(); err != nil {
		return err
	}
	if _, err := stdin.Write([]byte(target + "\n")); err != nil {
		_ = cmd.Process.Kill()
		return err
	}
	_ = stdin.Close()

	e.mu.Lock()
	previous := e.child
	e.child = cmd
	e.mu.Unlock()
	if previous != nil && previous.Process != nil {
		_ = previous.Process.Kill()
	}
	go func() {
		_ = cmd.Wait()
		e.mu.Lock()
		if e.child == cmd {
			e.child = nil
		}
		e.mu.Unlock()
	}()
	return nil
}

func (e *editorHost) idle() bool {
	e.mu.Lock()
	open := e.child != nil
	e.mu.Unlock()
	return lifecycle.EditorIdle(open, e.engine.State().Status)
}

func (e *editorHost) close() {
	e.mu.Lock()
	cmd := e.child
	e.child = nil
	e.mu.Unlock()
	if cmd != nil && cmd.Process != nil {
		_ = cmd.Process.Kill()
	}
}
