package cmd

import (
	"github.com/spf13/cobra"

	"github.com/ReelBolt/reelbolt/cli/internal/version"
)

func (a *app) versionCommand() *cobra.Command {
	return &cobra.Command{
		Use:   "version",
		Short: "Print the CLI version",
		Args:  cobra.NoArgs,
		RunE: func(*cobra.Command, []string) error {
			a.operation = "version"
			a.out.JSON, a.out.Quiet = a.flags.JSON, a.flags.Quiet
			if a.flags.JSON {
				return a.out.Result("version", map[string]string{"version": version.Version})
			}
			return a.out.Result("version", version.Version, version.Version)
		},
	}
}
