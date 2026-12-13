package main

import (
	"errors"
	"log"
	"os"

	"github.com/ReelBolt/reelbolt/runner/internal/config"
	"github.com/ReelBolt/reelbolt/runner/internal/ui"
	"github.com/ReelBolt/reelbolt/runner/internal/update"
)

func desktopUpdates(h *host, editor *editorHost) ui.DesktopUpdateOptions {
	relaunch := startupCommand()
	return ui.DesktopUpdateOptions{
		New: func(cfg *config.Config) (ui.DesktopUpdater, error) {
			up, err := update.NewConfiguredUpdater(cfg, Version, func(format string, args ...any) { log.Printf(format, args...) })
			if err != nil {
				return nil, err
			}
			up.Relaunch = relaunch
			return up, nil
		},
		Idle: editor.idle,
		Restart: func(out update.Outcome) error {
			if len(out.Relaunch) == 0 {
				return errors.New("update: no command to start the new version")
			}
			return update.RelaunchAfterExit(out.Relaunch)
		},
		Quit: h.quit,
	}
}

func startupCommand() []string {
	exe, err := os.Executable()
	if err != nil {
		exe = os.Args[0]
	}
	return append([]string{exe}, os.Args[1:]...)
}
