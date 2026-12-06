package cmd

import (
	"context"
	"io"
	"time"

	"github.com/spf13/cobra"

	"github.com/ReelBolt/reelbolt/cli/internal/config"
	"github.com/ReelBolt/reelbolt/cli/internal/exitcode"
	"github.com/ReelBolt/reelbolt/cli/internal/httpx"
	"github.com/ReelBolt/reelbolt/cli/internal/openapi"
	"github.com/ReelBolt/reelbolt/cli/internal/output"
	"github.com/ReelBolt/reelbolt/cli/internal/verbs"
	"github.com/ReelBolt/reelbolt/cli/internal/version"
)

type Env struct {
	Stdout      io.Writer
	Stderr      io.Writer
	Getenv      func(string) string
	Stdin       io.Reader
	OpenBrowser func(string) error
	Sleep       func(context.Context, time.Duration) error
}

type app struct {
	env       Env
	flags     config.Flags
	out       *output.Writer
	operation string
	specs     *openapi.Cache
}

func Execute(args []string, env Env) int {
	instance := &app{env: env, specs: openapi.NewCache()}
	instance.out = &output.Writer{Out: env.Stdout, Err: env.Stderr}
	root := instance.root()
	root.SetArgs(args)
	err := root.ExecuteContext(context.Background())
	if err == nil {
		return exitcode.OK
	}
	if exitcode.As(err) == nil {
		err = exitcode.Wrap(exitcode.Usage, "usage", err)
	}
	instance.out.Failure(instance.operation, err)
	return exitcode.From(err)
}

func (a *app) root() *cobra.Command {
	root := &cobra.Command{
		Use:           "reelbolt",
		Short:         "Command-line client for the ReelBolt public API",
		Version:       version.Version,
		SilenceUsage:  true,
		SilenceErrors: true,
	}
	root.SetOut(a.env.Stdout)
	root.SetErr(a.env.Stderr)
	root.SetVersionTemplate("reelbolt {{.Version}}\n")
	root.SetFlagErrorFunc(func(_ *cobra.Command, err error) error {
		return exitcode.Wrap(exitcode.Usage, "usage", err)
	})
	flags := root.PersistentFlags()
	flags.StringVar(&a.flags.Server, "server", "", "ReelBolt server URL (env REELBOLT_URL, default "+config.DefaultServer+")")
	flags.BoolVar(&a.flags.JSON, "json", false, "wrap the result in a JSON envelope")
	flags.BoolVar(&a.flags.Quiet, "quiet", false, "print only the ids a caller needs")
	flags.BoolVar(&a.flags.DryRun, "dry-run", false, "print the request with secrets redacted and send nothing")
	flags.BoolVar(&a.flags.Verbose, "verbose", false, "print diagnostics to stderr")
	flags.StringVar(&a.flags.Proxy, "proxy", "", "proxy URL to use instead of the environment")
	flags.BoolVar(&a.flags.NoProxy, "no-proxy", false, "do not use any proxy")
	flags.StringVar(&a.flags.CACert, "ca-cert", "", "extra PEM CA bundle to trust (env REELBOLT_CA_CERT)")
	flags.StringVar(&a.flags.PayloadRoot, "payload-root", "", "directory that local payload files must stay inside")
	root.AddCommand(a.versionCommand(), a.doctorCommand(), a.apiCommand(), a.schemaCommand(), a.searchCommand(), a.docsCommand(), a.authCommand())
	root.AddCommand(verbs.Build(a)...)
	return root
}

func (a *app) setup(operation string) (config.Config, *httpx.Client, error) {
	a.operation = operation
	cfg, err := config.Resolve(a.flags, a.env.Getenv)
	a.out.JSON, a.out.Quiet, a.out.Verbose = a.flags.JSON, a.flags.Quiet, a.flags.Verbose
	if err != nil {
		return cfg, nil, err
	}
	cfg.APIKey = ""
	client, err := httpx.New(httpx.Options{
		Server:  cfg.Server,
		Proxy:   cfg.Proxy,
		NoProxy: cfg.NoProxy,
		CACert:  cfg.CACert,
		Trace:   a.trace,
	})
	return cfg, client, err
}

func (a *app) trace(method, path string, status int) {
	a.out.Debugf("%s %s -> %d", method, path, status)
}

func (a *app) authenticatedClient(ctx context.Context, cfg config.Config) (*httpx.Client, error) {
	token := "dry-run"
	if !cfg.DryRun {
		stored, err := a.Token(ctx, cfg)
		if err != nil {
			if failure := exitcode.As(err); failure == nil || failure.Code != "not_signed_in" {
				return nil, err
			}
			stored = ""
		}
		token = stored
	}
	return httpx.New(httpx.Options{Server: cfg.Server, Proxy: cfg.Proxy, NoProxy: cfg.NoProxy, CACert: cfg.CACert, APIKey: token, Trace: a.trace})
}
