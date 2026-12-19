package cmd

import (
	"context"
	"encoding/json"
	"fmt"
	"io"
	"net/http"
	"os"
	"path/filepath"
	"strings"
	"time"

	"github.com/spf13/cobra"

	"github.com/ReelBolt/reelbolt/cli/internal/config"
	"github.com/ReelBolt/reelbolt/cli/internal/credstore"
	"github.com/ReelBolt/reelbolt/cli/internal/exitcode"
	"github.com/ReelBolt/reelbolt/cli/internal/httpx"
	"github.com/ReelBolt/reelbolt/cli/internal/oauth"
	"github.com/ReelBolt/reelbolt/cli/internal/targets"
)

const mePath = "/api/public/v1/me"

type loginFlags struct {
	noBrowser  bool
	device     bool
	apiKey     bool
	tokenStdin bool
	scopes     []string
}

type LoginResult struct {
	Server                string   `json:"server"`
	Method                string   `json:"method"`
	Scopes                []string `json:"scopes"`
	StoredIn              string   `json:"storedIn"`
	PreviousGrantRevoked  *bool    `json:"previousGrantRevoked,omitempty"`
	PreviousRevokeMessage string   `json:"previousRevokeMessage,omitempty"`
}

func (r LoginResult) text() string {
	var builder strings.Builder
	fmt.Fprintf(&builder, "signed in to %s\nmethod: %s\nscopes: %s\nstored in: %s", r.Server, r.Method, strings.Join(r.Scopes, " "), r.StoredIn)
	if r.PreviousGrantRevoked != nil && !*r.PreviousGrantRevoked {
		fmt.Fprintf(&builder, "\nthe previous grant could not be revoked on the server (%s); it may remain valid until it expires", r.PreviousRevokeMessage)
	}
	return builder.String()
}

type StatusResult struct {
	SignedIn     bool     `json:"signedIn"`
	Server       string   `json:"server"`
	Method       string   `json:"method"`
	Source       string   `json:"source"`
	Identity     string   `json:"identity"`
	Organization string   `json:"organization"`
	Scopes       []string `json:"scopes"`
	ExpiresAt    string   `json:"expiresAt"`
}

func (r StatusResult) text() string {
	expires := r.ExpiresAt
	if expires == "" {
		expires = "none"
	}
	return fmt.Sprintf("signed in to %s\nmethod: %s\nsource: %s\nidentity: %s\norganization: %s\nscopes: %s\nexpires: %s",
		r.Server, r.Method, r.Source, r.Identity, r.Organization, strings.Join(r.Scopes, " "), expires)
}

type LogoutReport struct {
	Server               string `json:"server"`
	WasSignedIn          bool   `json:"wasSignedIn"`
	LocalRecordRemoved   bool   `json:"localRecordRemoved"`
	ServerGrantRevoked   bool   `json:"serverGrantRevoked"`
	ServerGrantMayRemain bool   `json:"serverGrantMayRemain"`
	Message              string `json:"message"`
}

type meView struct {
	User *struct {
		Email string `json:"email"`
	} `json:"user"`
	Key *struct {
		Name      string   `json:"name"`
		Scopes    []string `json:"scopes"`
		ExpiresAt *string  `json:"expiresAt"`
	} `json:"key"`
	Organization struct {
		Name string `json:"name"`
	} `json:"organization"`
	Scopes    []string `json:"scopes"`
	ExpiresAt *string  `json:"expiresAt"`
	ActingAs  struct {
		Type string `json:"type"`
		Name string `json:"name"`
	} `json:"actingAs"`
}

func (m meView) scopes() []string {
	if m.Key != nil && len(m.Key.Scopes) > 0 {
		return m.Key.Scopes
	}
	if m.Scopes == nil {
		return []string{}
	}
	return m.Scopes
}

func (m meView) expiresAt() string {
	switch {
	case m.ExpiresAt != nil:
		return *m.ExpiresAt
	case m.Key != nil && m.Key.ExpiresAt != nil:
		return *m.Key.ExpiresAt
	}
	return ""
}

func (m meView) identity() string {
	if m.User != nil && m.User.Email != "" {
		return m.User.Email
	}
	if m.ActingAs.Name != "" {
		return m.ActingAs.Name
	}
	if m.Key != nil {
		return m.Key.Name
	}
	return ""
}

func (a *app) stdin() io.Reader {
	if a.env.Stdin != nil {
		return a.env.Stdin
	}
	return os.Stdin
}

func (a *app) configDir() (string, error) {
	if dir := a.env.Getenv("REELBOLT_CONFIG_DIR"); dir != "" {
		return dir, nil
	}
	base, err := os.UserConfigDir()
	if err != nil {
		return "", exitcode.New(exitcode.Unexpected, "config_dir_unavailable", "no user configuration directory is available; set REELBOLT_CONFIG_DIR")
	}
	return filepath.Join(base, "reelbolt"), nil
}

var errAuthLocal = exitcode.New(exitcode.Usage, "auth_not_applicable_locally", "a local target is authenticated by its engine token; sign-in commands apply to hosted targets only")

func (a *app) setupHostedAuth(operation string) (config.Config, error) {
	cfg, err := a.resolveConfig(operation)
	if err != nil {
		return cfg, err
	}
	if cfg.Target.Kind == targets.KindLocal {
		return cfg, errAuthLocal
	}
	cfg, _, err = a.setup(operation)
	return cfg, err
}

func (a *app) session(cfg config.Config) (*oauth.Session, error) {
	if cfg.Target.Kind == targets.KindLocal {
		return nil, errAuthLocal
	}
	dir, err := a.configDir()
	if err != nil {
		return nil, err
	}
	httpClient, err := oauth.NewHTTPClient(oauth.HTTPOptions{Proxy: cfg.Proxy, NoProxy: cfg.NoProxy, CACert: cfg.CACert})
	if err != nil {
		return nil, err
	}
	return &oauth.Session{
		Store:  credstore.New(credstore.Options{Dir: dir, NoKeyring: a.env.Getenv("REELBOLT_NO_KEYRING") == "1"}),
		Client: &oauth.Client{Server: cfg.Server, HTTP: httpClient},
		Origin: credstore.Origin(cfg.Server),
		Getenv: a.sessionGetenv(cfg),
	}, nil
}

func (a *app) Token(ctx context.Context, cfg config.Config) (string, error) {
	session, err := a.session(cfg)
	if err != nil {
		return "", err
	}
	return session.Token(ctx)
}

func (a *app) refreshedToken(ctx context.Context, cfg config.Config) (string, bool, error) {
	if cfg.Target.Kind == targets.KindLocal || cfg.DryRun {
		return "", false, nil
	}
	session, err := a.session(cfg)
	if err != nil {
		return "", false, err
	}
	if session.EnvKey() != "" {
		return "", false, nil
	}
	return session.ForceRefresh(ctx)
}

func loginRequiredFailure() error {
	return exitcode.New(exitcode.Auth, "login_required", "the sign-in expired or was revoked; run reelbolt auth login")
}

func (a *app) clientWith(cfg config.Config, token string) (*httpx.Client, error) {
	return httpx.New(httpx.Options{Server: cfg.Server, Proxy: cfg.Proxy, NoProxy: cfg.NoProxy, CACert: cfg.CACert, APIKey: token, Trace: a.trace})
}

func (a *app) fetchMe(ctx context.Context, cfg config.Config, token string) (meView, error) {
	client, err := a.clientWith(cfg, token)
	if err != nil {
		return meView{}, err
	}
	response, err := client.Do(ctx, httpx.Request{Method: http.MethodGet, Path: mePath})
	if err != nil {
		return meView{}, err
	}
	if response.Status != http.StatusOK {
		if failure := response.Err(); failure != nil {
			return meView{}, failure
		}
		return meView{}, exitcode.New(exitcode.Network, "unexpected_status", fmt.Sprintf("the server answered HTTP %d for the identity request", response.Status))
	}
	var view meView
	if err := json.Unmarshal(response.Body, &view); err != nil {
		return meView{}, exitcode.New(exitcode.Unexpected, "me_unreadable", "the identity answer could not be read")
	}
	return view, nil
}

func (a *app) authCommand() *cobra.Command {
	auth := &cobra.Command{Use: "auth", Short: "Sign in to ReelBolt and manage the stored credential"}
	auth.AddCommand(a.loginCommand(), a.statusCommand(), a.logoutCommand())
	return auth
}

func (a *app) loginCommand() *cobra.Command {
	var flags loginFlags
	command := &cobra.Command{
		Use:   "login",
		Short: "Sign in with the browser, a device code or an API key",
		Args:  cobra.NoArgs,
		RunE: func(cmd *cobra.Command, _ []string) error {
			return a.runLogin(cmd.Context(), flags)
		},
	}
	command.Flags().BoolVar(&flags.noBrowser, "no-browser", false, "print the sign-in address instead of opening a browser")
	command.Flags().BoolVar(&flags.device, "device", false, "sign in with a device code, for machines without a browser")
	command.Flags().BoolVar(&flags.apiKey, "api-key", false, "store an API key instead of signing in with OAuth")
	command.Flags().BoolVar(&flags.tokenStdin, "token-stdin", false, "read the API key from standard input")
	command.Flags().StringSliceVar(&flags.scopes, "scope", nil, "scopes to request, replacing the default list")
	return command
}

func (a *app) runLogin(ctx context.Context, flags loginFlags) error {
	cfg, err := a.setupHostedAuth("auth.login")
	if err != nil {
		return err
	}
	chosen := 0
	for _, set := range []bool{flags.noBrowser, flags.device, flags.apiKey} {
		if set {
			chosen++
		}
	}
	if chosen > 1 {
		return exitcode.New(exitcode.Usage, "login_method_conflict", "choose one of --no-browser, --device and --api-key")
	}
	if flags.tokenStdin && !flags.apiKey {
		return exitcode.New(exitcode.Usage, "token_stdin_needs_api_key", "--token-stdin only applies with --api-key")
	}
	session, err := a.session(cfg)
	if err != nil {
		return err
	}
	var record credstore.Record
	switch {
	case flags.apiKey:
		record, err = a.apiKeyRecord(ctx, cfg, flags.tokenStdin)
	default:
		record, err = a.oauthRecord(ctx, session, flags)
	}
	if err != nil {
		return err
	}
	installed, err := session.Install(ctx, record)
	if err != nil {
		return err
	}
	result := LoginResult{Server: session.Origin, Method: record.Method, Scopes: scopesOrEmpty(record), StoredIn: installed.Where}
	if installed.Replaced {
		revoked := installed.RevokeFailed == nil
		result.PreviousGrantRevoked = &revoked
		if !revoked {
			result.PreviousRevokeMessage = exitcode.Ensure(installed.RevokeFailed).Message
		}
	}
	a.warnQuiet(installed.RevokeFailed, "the previous grant could not be revoked on the server; it may remain valid until it expires")
	return a.out.Result("auth.login", loginOutput(a.flags.JSON, result))
}

func scopesOrEmpty(record credstore.Record) []string {
	if scopes := record.Scopes(); scopes != nil {
		return scopes
	}
	return []string{}
}

func loginOutput(asJSON bool, result LoginResult) any {
	if asJSON {
		return result
	}
	return result.text()
}

func (a *app) oauthRecord(ctx context.Context, session *oauth.Session, flags loginFlags) (credstore.Record, error) {
	scopes := flags.scopes
	if len(scopes) == 0 {
		scopes = oauth.DefaultScopes
	}
	scope := strings.Join(scopes, " ")
	var tokens oauth.Tokens
	var err error
	if flags.device {
		tokens, err = session.Client.DeviceLogin(ctx, oauth.DeviceFlowSettings{Scope: scope, Out: a.env.Stderr})
	} else {
		open := a.env.OpenBrowser
		if open == nil {
			open = openBrowser
		}
		tokens, err = session.Client.LoopbackLogin(ctx, oauth.LoopbackOptions{
			Scope:     scope,
			NoBrowser: flags.noBrowser,
			Open:      open,
			Stdin:     a.stdin(),
			Out:       a.env.Stderr,
		})
	}
	if err != nil {
		return credstore.Record{}, err
	}
	record := oauth.RecordFromTokens(session.Origin, tokens, time.Now())
	if record.Scope == "" {
		record.Scope = scope
	}
	return record, nil
}

func (a *app) apiKeyRecord(ctx context.Context, cfg config.Config, fromStdin bool) (credstore.Record, error) {
	key, err := a.readAPIKey(fromStdin)
	if err != nil {
		return credstore.Record{}, err
	}
	view, err := a.fetchMe(ctx, cfg, key)
	if err != nil {
		return credstore.Record{}, err
	}
	record := credstore.Record{
		Server:      credstore.Origin(cfg.Server),
		Method:      credstore.MethodAPIKey,
		AccessToken: key,
		Scope:       strings.Join(view.scopes(), " "),
	}
	return record, nil
}

func (a *app) readAPIKey(fromStdin bool) (string, error) {
	var line string
	var err error
	input := a.stdin()
	switch {
	case fromStdin:
		line, err = readLine(input)
	default:
		file, isFile := input.(*os.File)
		if !isFile || !isTerminal(file) {
			return "", exitcode.New(exitcode.Usage, "api_key_needs_terminal", "no terminal to prompt on; pass the key with --token-stdin")
		}
		fmt.Fprint(a.env.Stderr, "API key: ")
		line, err = readSecretLine(file)
		fmt.Fprintln(a.env.Stderr)
	}
	key := strings.TrimSpace(line)
	if err != nil || key == "" {
		return "", exitcode.New(exitcode.Usage, "api_key_empty", "no API key was provided")
	}
	return key, nil
}

func readLine(input io.Reader) (string, error) {
	var builder strings.Builder
	buffer := make([]byte, 1)
	for {
		count, err := input.Read(buffer)
		if count > 0 {
			if buffer[0] == '\n' {
				return builder.String(), nil
			}
			builder.WriteByte(buffer[0])
		}
		if err != nil {
			if err == io.EOF {
				return builder.String(), nil
			}
			return builder.String(), err
		}
	}
}

func isTerminal(file *os.File) bool {
	info, err := file.Stat()
	return err == nil && info.Mode()&os.ModeCharDevice != 0
}

func (a *app) statusCommand() *cobra.Command {
	return &cobra.Command{
		Use:   "status",
		Short: "Show who is signed in, the granted scopes and when the grant ends",
		Args:  cobra.NoArgs,
		RunE: func(cmd *cobra.Command, _ []string) error {
			return a.runStatus(cmd.Context())
		},
	}
}

func (a *app) runStatus(ctx context.Context) error {
	cfg, _, err := a.setup("auth.status")
	if err != nil {
		return err
	}
	if cfg.Target.Kind == targets.KindLocal {
		result := StatusResult{SignedIn: true, Server: cfg.Server.String(), Method: "engine token", Source: "local engine", Scopes: []string{}}
		if a.flags.JSON {
			return a.out.Result("auth.status", result)
		}
		return a.out.Result("auth.status", result.text())
	}
	session, err := a.session(cfg)
	if err != nil {
		return err
	}
	token, err := session.Token(ctx)
	if err != nil {
		return err
	}
	method, source := credstore.MethodAPIKey, "env "+oauth.APIKeyEnv
	if session.EnvKey() == "" {
		record, where, err := session.Current()
		if err != nil {
			return err
		}
		method, source = record.Method, where
	}
	view, err := a.fetchMe(ctx, cfg, token)
	if err != nil {
		return err
	}
	result := StatusResult{
		SignedIn:     true,
		Server:       session.Origin,
		Method:       method,
		Source:       source,
		Identity:     view.identity(),
		Organization: view.Organization.Name,
		Scopes:       view.scopes(),
		ExpiresAt:    view.expiresAt(),
	}
	if a.flags.JSON {
		return a.out.Result("auth.status", result)
	}
	return a.out.Result("auth.status", result.text())
}

func (a *app) logoutCommand() *cobra.Command {
	return &cobra.Command{
		Use:   "logout",
		Short: "Revoke the grant on the server and remove the stored credential",
		Args:  cobra.NoArgs,
		RunE: func(cmd *cobra.Command, _ []string) error {
			return a.runLogout(cmd.Context())
		},
	}
}

func (a *app) runLogout(ctx context.Context) error {
	cfg, err := a.setupHostedAuth("auth.logout")
	if err != nil {
		return err
	}
	session, err := a.session(cfg)
	if err != nil {
		return err
	}
	outcome, err := session.Logout(ctx)
	if err != nil {
		return err
	}
	report := LogoutReport{
		Server:               session.Origin,
		WasSignedIn:          outcome.SignedIn,
		LocalRecordRemoved:   outcome.SignedIn,
		ServerGrantRevoked:   outcome.Revoked,
		ServerGrantMayRemain: outcome.ServerGrantMayRemain,
	}
	switch {
	case !outcome.SignedIn:
		report.Message = "not signed in; nothing to remove"
	case outcome.Revoked:
		report.Message = "signed out; the grant was revoked on the server and the local credential was removed"
	case outcome.Method == credstore.MethodAPIKey:
		report.Message = "the local credential was removed; the API key itself stays valid until it is revoked in the app"
	default:
		report.Message = fmt.Sprintf("the local credential was removed, but revoking the grant on the server failed (%s); it may remain valid until it expires", exitcode.Ensure(outcome.RevokeError).Message)
	}
	a.warnQuiet(outcome.RevokeError, report.Message)
	if a.flags.JSON {
		return a.out.Result("auth.logout", report)
	}
	return a.out.Result("auth.logout", report.Message)
}

func (a *app) fillDoctorAuth(ctx context.Context, cfg config.Config, report *DoctorReport) {
	session, err := a.session(cfg)
	if err != nil {
		return
	}
	token, err := session.Token(ctx)
	if err != nil {
		return
	}
	view, err := a.fetchMe(ctx, cfg, token)
	if err != nil {
		return
	}
	report.SignedIn = true
	report.Scopes = view.scopes()
}

func (a *app) warnQuiet(failure error, message string) {
	if failure == nil || !a.flags.Quiet || a.flags.JSON {
		return
	}
	fmt.Fprintf(a.env.Stderr, "error [revoke_failed]: %s\n", message)
}

func (a *app) sessionGetenv(cfg config.Config) func(string) string {
	if !cfg.EnvKeyIgnored {
		return a.env.Getenv
	}
	return func(name string) string {
		if name == oauth.APIKeyEnv {
			return ""
		}
		return a.env.Getenv(name)
	}
}
