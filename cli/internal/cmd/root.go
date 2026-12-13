package cmd

import (
	"context"
	"io"
	"time"

	"github.com/spf13/cobra"

	"github.com/ReelBolt/reelbolt/cli/internal/config"
	"github.com/ReelBolt/reelbolt/cli/internal/engine"
	"github.com/ReelBolt/reelbolt/cli/internal/exitcode"
	"github.com/ReelBolt/reelbolt/cli/internal/httpx"
	"github.com/ReelBolt/reelbolt/cli/internal/openapi"
	"github.com/ReelBolt/reelbolt/cli/internal/output"
	"github.com/ReelBolt/reelbolt/cli/internal/targets"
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
	EngineTune  func(engine.Options) engine.Options
}

type app struct {
	env       Env
	flags     config.Flags
	out       *output.Writer
	operation string
	specs     *openapi.Cache
	engineKey string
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
	flags.StringVar(&a.flags.Target, "target", "", "named target from the config file (env REELBOLT_TARGET)")
	flags.BoolVar(&a.flags.JSON, "json", false, "wrap the result in a JSON envelope")
	flags.BoolVar(&a.flags.Quiet, "quiet", false, "print only the ids a caller needs")
	flags.BoolVar(&a.flags.DryRun, "dry-run", false, "print the request with secrets redacted and send nothing")
	flags.BoolVar(&a.flags.Verbose, "verbose", false, "print diagnostics to stderr")
	flags.StringVar(&a.flags.Proxy, "proxy", "", "proxy URL to use instead of the environment")
	flags.BoolVar(&a.flags.NoProxy, "no-proxy", false, "do not use any proxy")
	flags.StringVar(&a.flags.CACert, "ca-cert", "", "extra PEM CA bundle to trust (env REELBOLT_CA_CERT)")
	flags.StringVar(&a.flags.PayloadRoot, "payload-root", "", "directory that local payload files must stay inside")
	root.AddCommand(a.versionCommand(), a.doctorCommand(), a.apiCommand(), a.schemaCommand(), a.searchCommand(), a.docsCommand(), a.authCommand(), a.targetCommand(), a.engineCommand())
	root.AddCommand(verbs.Build(a)...)
	return root
}

func (a *app) resolveConfig(operation string) (config.Config, error) {
	a.operation = operation
	cfg, err := targets.Resolve(a.flags, a.env.Getenv)
	a.out.JSON, a.out.Quiet, a.out.Verbose = a.flags.JSON, a.flags.Quiet, a.flags.Verbose
	return cfg, err
}

func (a *app) engineOptions(cfg config.Config) engine.Options {
	options := engine.Options{Root: cfg.Target.Root, EnginePath: cfg.Target.Engine}
	if a.env.EngineTune != nil {
		options = a.env.EngineTune(options)
	}
	return options
}

func (a *app) attachEngine(ctx context.Context, cfg config.Config) (config.Config, error) {
	handshake, err := engine.Ensure(a.engineOptions(cfg))
	if err != nil {
		return cfg, err
	}
	if err := engine.Confirm(ctx, handshake); err != nil {
		return cfg, err
	}
	server, err := config.ParseServer(handshake.URL)
	if err != nil {
		return cfg, err
	}
	cfg.Server = server
	cfg.Proxy = ""
	cfg.NoProxy = true
	cfg.APIKey = ""
	cfg.EnvKeyIgnored = true
	a.engineKey = handshake.Token
	return cfg, nil
}

func (a *app) setup(operation string) (config.Config, *httpx.Client, error) {
	cfg, err := a.resolveConfig(operation)
	if err != nil {
		return cfg, nil, err
	}
	local := cfg.Target.Kind == targets.KindLocal
	if local {
		if cfg, err = a.attachEngine(context.Background(), cfg); err != nil {
			return cfg, nil, err
		}
	}
	cfg.APIKey = ""
	client, err := httpx.New(httpx.Options{
		APIKey:  a.engineKey,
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
	if cfg.Target.Kind == targets.KindLocal {
		if !cfg.DryRun {
			token = a.engineKey
		}
	} else if !cfg.DryRun {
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
