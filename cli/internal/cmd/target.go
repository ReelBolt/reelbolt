package cmd

import (
	"fmt"
	"runtime"
	"strings"

	"github.com/spf13/cobra"

	"github.com/ReelBolt/reelbolt/cli/internal/exitcode"
	"github.com/ReelBolt/reelbolt/cli/internal/targets"
)

type targetEntry struct {
	Name     string `json:"name"`
	Kind     string `json:"kind"`
	Endpoint string `json:"endpoint"`
	Engine   string `json:"engine,omitempty"`
	Default  bool   `json:"default"`
}

func (a *app) targetCommand() *cobra.Command {
	command := &cobra.Command{Use: "target", Short: "Manage the named targets in the config file"}
	var kind, root, engine string
	add := &cobra.Command{
		Use:   "add <name> --kind hosted --server URL | --kind local --root DIR [--engine PATH]",
		Short: "Add a target",
		Args:  cobra.ExactArgs(1),
		RunE: func(_ *cobra.Command, args []string) error {
			return a.targetAdd(targets.Target{Name: args[0], Kind: kind, Server: a.flags.Server, Root: root, Engine: engine})
		},
	}
	add.Flags().StringVar(&kind, "kind", "", "hosted or local")
	add.Flags().StringVar(&root, "root", "", "engine root directory of a local target")
	add.Flags().StringVar(&engine, "engine", "", "path to reelbolt-engine for a local target")
	command.AddCommand(
		&cobra.Command{Use: "list", Short: "List the configured targets", Args: cobra.NoArgs, RunE: func(*cobra.Command, []string) error { return a.targetList() }},
		add,
		&cobra.Command{Use: "use <name>", Short: "Make a target the default", Args: cobra.ExactArgs(1), RunE: func(_ *cobra.Command, args []string) error { return a.targetUse(args[0]) }},
		&cobra.Command{Use: "remove <name>", Short: "Remove a target", Args: cobra.ExactArgs(1), RunE: func(_ *cobra.Command, args []string) error { return a.targetRemove(args[0]) }},
	)
	return command
}

func (a *app) loadTargets(operation string) (string, targets.File, error) {
	a.operation = operation
	a.out.JSON, a.out.Quiet, a.out.Verbose = a.flags.JSON, a.flags.Quiet, a.flags.Verbose
	path := targets.Path(a.env.Getenv, runtime.GOOS)
	file, err := targets.Load(path)
	return path, file, err
}

func (a *app) targetList() error {
	_, file, err := a.loadTargets("target.list")
	if err != nil {
		return err
	}
	entries := make([]targetEntry, 0, len(file.Targets))
	for _, name := range file.Names() {
		target := file.Targets[name]
		entries = append(entries, targetEntry{Name: name, Kind: target.Kind, Endpoint: target.Endpoint(), Engine: target.Engine, Default: name == file.Default})
	}
	if a.flags.JSON {
		return a.out.Result("target.list", entries)
	}
	var builder strings.Builder
	for index, entry := range entries {
		if index > 0 {
			builder.WriteString("\n")
		}
		marker := " "
		if entry.Default {
			marker = "*"
		}
		fmt.Fprintf(&builder, "%s %s\t%s\t%s", marker, entry.Name, entry.Kind, entry.Endpoint)
	}
	return a.out.Result("target.list", builder.String(), names(entries)...)
}

func names(entries []targetEntry) []string {
	result := make([]string, 0, len(entries))
	for _, entry := range entries {
		result = append(result, entry.Name)
	}
	return result
}

func (a *app) targetAdd(target targets.Target) error {
	path, file, err := a.loadTargets("target.add")
	if err != nil {
		return err
	}
	if err := targets.Validate(target); err != nil {
		return err
	}
	if _, exists := file.Targets[target.Name]; exists {
		return exitcode.New(exitcode.Usage, "target_exists", "a target named "+target.Name+" already exists")
	}
	file.Targets[target.Name] = target
	if err := targets.Save(path, file); err != nil {
		return err
	}
	return a.out.Result("target.add", map[string]string{"name": target.Name, "kind": target.Kind}, target.Name)
}

func (a *app) targetUse(name string) error {
	path, file, err := a.loadTargets("target.use")
	if err != nil {
		return err
	}
	if _, exists := file.Targets[name]; !exists {
		return exitcode.New(exitcode.Usage, "target_unknown", "no target named "+name+"; run 'reelbolt target list'")
	}
	file.Default = name
	if err := targets.Save(path, file); err != nil {
		return err
	}
	return a.out.Result("target.use", map[string]string{"default": name}, name)
}

func (a *app) targetRemove(name string) error {
	path, file, err := a.loadTargets("target.remove")
	if err != nil {
		return err
	}
	if _, exists := file.Targets[name]; !exists {
		return exitcode.New(exitcode.Usage, "target_unknown", "no target named "+name+"; run 'reelbolt target list'")
	}
	delete(file.Targets, name)
	if file.Default == name {
		file.Default = ""
	}
	if err := targets.Save(path, file); err != nil {
		return err
	}
	return a.out.Result("target.remove", map[string]string{"removed": name}, name)
}
