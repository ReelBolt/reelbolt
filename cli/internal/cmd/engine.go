package cmd

import (
	"context"
	"strconv"
	"time"

	"github.com/spf13/cobra"

	"github.com/ReelBolt/reelbolt/cli/internal/config"
	"github.com/ReelBolt/reelbolt/cli/internal/engine"
	"github.com/ReelBolt/reelbolt/cli/internal/exitcode"
	"github.com/ReelBolt/reelbolt/cli/internal/targets"
)

type engineStatus struct {
	Running bool   `json:"running"`
	URL     string `json:"url,omitempty"`
	PID     int    `json:"pid,omitempty"`
	Root    string `json:"root"`
}

func (a *app) engineCommand() *cobra.Command {
	command := &cobra.Command{Use: "engine", Short: "Manage the local engine of a local target"}
	var lines int
	logs := &cobra.Command{Use: "logs", Short: "Print the end of the engine log", Args: cobra.NoArgs, RunE: func(*cobra.Command, []string) error {
		return a.engineLogs(lines)
	}}
	logs.Flags().IntVar(&lines, "lines", 50, "number of log lines to print")
	command.AddCommand(
		&cobra.Command{Use: "start", Short: "Start the engine if it is not running", Args: cobra.NoArgs, RunE: func(cmd *cobra.Command, _ []string) error { return a.engineStart(cmd.Context()) }},
		&cobra.Command{Use: "stop", Short: "Stop the engine", Args: cobra.NoArgs, RunE: func(*cobra.Command, []string) error { return a.engineStop() }},
		&cobra.Command{Use: "status", Short: "Report whether the engine is running", Args: cobra.NoArgs, RunE: func(*cobra.Command, []string) error { return a.engineStatus() }},
		logs,
	)
	return command
}

func (a *app) localConfig(operation string) (config.Config, error) {
	cfg, err := a.resolveConfig(operation)
	if err != nil {
		return cfg, err
	}
	if cfg.Target.Kind != targets.KindLocal {
		return cfg, exitcode.New(exitcode.Usage, "engine_commands_local_only", "engine commands need a local target; choose one with --target")
	}
	return cfg, nil
}

func (a *app) engineStart(_ context.Context) error {
	cfg, err := a.localConfig("engine.start")
	if err != nil {
		return err
	}
	handshake, err := engine.Ensure(a.engineOptions(cfg))
	if err != nil {
		return err
	}
	return a.out.Result("engine.start", engineStatus{Running: true, URL: handshake.URL, PID: handshake.PID, Root: cfg.Target.Root})
}

func (a *app) engineStop() error {
	cfg, err := a.localConfig("engine.stop")
	if err != nil {
		return err
	}
	stopped, err := engine.Stop(context.Background(), cfg.Target.Root, time.Sleep)
	if err != nil {
		return err
	}
	return a.out.Result("engine.stop", map[string]bool{"stopped": stopped})
}

func (a *app) engineStatus() error {
	cfg, err := a.localConfig("engine.status")
	if err != nil {
		return err
	}
	handshake, running, err := engine.Running(cfg.Target.Root)
	if err != nil {
		return err
	}
	status := engineStatus{Running: running, Root: cfg.Target.Root}
	if running {
		status.URL, status.PID = handshake.URL, handshake.PID
	}
	if a.flags.JSON {
		return a.out.Result("engine.status", status)
	}
	text := "stopped"
	if running {
		text = "running " + status.URL + " pid " + strconv.Itoa(status.PID)
	}
	return a.out.Result("engine.status", text)
}

func (a *app) engineLogs(lines int) error {
	cfg, err := a.localConfig("engine.logs")
	if err != nil {
		return err
	}
	text, err := engine.Tail(cfg.Target.Root, lines)
	if err != nil {
		return err
	}
	return a.out.Result("engine.logs", text)
}
