package verbs

import (
	"fmt"
	"net/http"
	"slices"
	"sort"
	"strings"

	"github.com/spf13/cobra"
	"github.com/spf13/pflag"

	"github.com/ReelBolt/reelbolt/cli/internal/exitcode"
)

var entityAliases = map[string][]string{
	"picture-documents": {"picture", "pictures"},
}

func Build(host Host) []*cobra.Command {
	entities := map[string]*cobra.Command{}
	for _, op := range Operations {
		group := entityCommand(entities, op.Entity)
		group.AddCommand(verbCommand(host, op))
	}
	for _, extra := range extras(host) {
		group := entityCommand(entities, extra.entity)
		group.AddCommand(extra.command)
	}
	names := make([]string, 0, len(entities))
	for name := range entities {
		names = append(names, name)
	}
	sort.Strings(names)
	commands := make([]*cobra.Command, 0, len(names))
	for _, name := range names {
		commands = append(commands, entities[name])
	}
	return commands
}

func entityCommand(entities map[string]*cobra.Command, name string) *cobra.Command {
	if group, ok := entities[name]; ok {
		return group
	}
	group := &cobra.Command{Use: name, Short: "Operations on " + name, Aliases: entityAliases[name]}
	entities[name] = group
	return group
}

func verbCommand(host Host, op Operation) *cobra.Command {
	var options CallOptions
	command := &cobra.Command{
		Use:     op.Verb,
		Aliases: op.Aliases,
		Short:   op.Summary,
		Long:    helpText(op),
		Example: op.Example,
		Args:    cobra.NoArgs,
		RunE: func(cmd *cobra.Command, _ []string) error {
			if err := collect(cmd.Flags(), op, &options); err != nil {
				return err
			}
			return Invoke(cmd.Context(), host, op.Name, op.Name, options)
		},
	}
	declare(command.Flags(), op)
	if op.HasBody {
		flags := command.Flags()
		flags.StringVar(&options.File, "file", "", "read the JSON body from a file under the payload root")
		flags.BoolVar(&options.Stdin, "stdin", false, "read the JSON body from standard input")
		flags.StringVar(&options.Body, "body", "", "the JSON body inline")
	}
	if op.Method != http.MethodGet && op.Method != http.MethodHead {
		command.Flags().StringVar(&options.IdempotencyKey, "idempotency-key", "", "override the derived Idempotency-Key of this mutation")
	}
	return command
}

func helpText(op Operation) string {
	text := op.Summary
	if len(op.Scopes) > 0 {
		text += "\n\nRequired scopes: " + strings.Join(op.Scopes, ", ")
	}
	return text + fmt.Sprintf("\n\nCalls %s %s", op.Method, op.Path)
}

func declare(flags *pflag.FlagSet, op Operation) {
	for _, param := range op.PathParams {
		declareString(flags, param, "path parameter "+param.Name)
	}
	for _, param := range op.QueryParams {
		usage := "query parameter " + param.Name
		if len(param.Enum) > 0 {
			usage += " (" + strings.Join(param.Enum, "|") + ")"
		}
		switch param.Type {
		case "integer":
			flags.Int(param.Flag, 0, usage)
			if param.Alias != "" {
				flags.Int(param.Alias, 0, usage)
				_ = flags.MarkHidden(param.Alias)
			}
		case "boolean":
			flags.Bool(param.Flag, false, usage)
			if param.Alias != "" {
				flags.Bool(param.Alias, false, usage)
				_ = flags.MarkHidden(param.Alias)
			}
		default:
			declareString(flags, param, usage)
		}
	}
}

func declareString(flags *pflag.FlagSet, param Param, usage string) {
	flags.String(param.Flag, "", usage)
	if param.Alias != "" {
		flags.String(param.Alias, "", usage)
		_ = flags.MarkHidden(param.Alias)
	}
}

func changedFlag(flags *pflag.FlagSet, param Param) (string, bool) {
	for _, name := range []string{param.Flag, param.Alias} {
		if name != "" && flags.Changed(name) {
			return flags.Lookup(name).Value.String(), true
		}
	}
	return "", false
}

func collect(flags *pflag.FlagSet, op Operation, options *CallOptions) error {
	options.Params, options.Queries = nil, nil
	for _, param := range op.PathParams {
		value, ok := changedFlag(flags, param)
		if !ok || value == "" {
			return exitcode.New(exitcode.Usage, "missing_flag", fmt.Sprintf("--%s is required", param.Flag))
		}
		options.Params = append(options.Params, param.Name+"="+value)
	}
	for _, param := range op.QueryParams {
		value, ok := changedFlag(flags, param)
		if !ok {
			if param.Required {
				return exitcode.New(exitcode.Usage, "missing_flag", fmt.Sprintf("--%s is required", param.Flag))
			}
			continue
		}
		if len(param.Enum) > 0 && !slices.Contains(param.Enum, value) {
			return exitcode.New(exitcode.Usage, "flag_invalid", fmt.Sprintf("--%s must be one of %s", param.Flag, strings.Join(param.Enum, ", ")))
		}
		options.Queries = append(options.Queries, param.Name+"="+value)
	}
	return nil
}
