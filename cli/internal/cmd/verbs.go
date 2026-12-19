package cmd

import (
	"context"
	"io"
	"net/http"
	"net/netip"
	"net/url"
	"os"
	"os/signal"
	"strings"
	"syscall"
	"time"

	"github.com/ReelBolt/reelbolt/cli/internal/config"
	"github.com/ReelBolt/reelbolt/cli/internal/exitcode"
	"github.com/ReelBolt/reelbolt/cli/internal/httpx"
	"github.com/ReelBolt/reelbolt/cli/internal/openapi"
	"github.com/ReelBolt/reelbolt/cli/internal/payload"
	"github.com/ReelBolt/reelbolt/cli/internal/verbs"
)

type apiSession struct {
	app      *app
	cfg      config.Config
	client   *httpx.Client
	document *openapi.Document
	authed   *httpx.Client
}

func (a *app) openSession(ctx context.Context, label string) (*apiSession, error) {
	holder, document, err := a.loadSpec(ctx, label)
	if err != nil {
		return nil, err
	}
	return &apiSession{app: a, cfg: holder.cfg, client: holder.client, document: document}, nil
}

func (s *apiSession) authenticated(ctx context.Context) (*httpx.Client, error) {
	if s.authed != nil {
		return s.authed, nil
	}
	client, err := s.app.authenticatedClient(ctx, s.cfg)
	if err != nil {
		return nil, err
	}
	s.authed = client
	return client, nil
}

func (s *apiSession) request(name string, options callOptions) (httpx.Request, error) {
	op, err := s.app.findServed(s.cfg, s.document, name)
	if err != nil {
		return httpx.Request{}, err
	}
	return s.app.buildCall(s.cfg, s.document, op, options)
}

func (s *apiSession) preview(ctx context.Context, name string, options callOptions) (httpx.Preview, error) {
	request, err := s.request(name, options)
	if err != nil {
		return httpx.Preview{}, err
	}
	client, err := s.authenticated(ctx)
	if err != nil {
		return httpx.Preview{}, err
	}
	return client.Preview(request)
}

func (s *apiSession) send(ctx context.Context, name string, options callOptions) (*httpx.Response, error) {
	request, err := s.request(name, options)
	if err != nil {
		return nil, err
	}
	client, err := s.authenticated(ctx)
	if err != nil {
		return nil, err
	}
	response, err := client.Do(ctx, request)
	if err != nil {
		return nil, err
	}
	if response.Status == http.StatusUnauthorized {
		return s.retryAfterRefresh(ctx, request, response)
	}
	if failure := response.Err(); failure != nil {
		return nil, failure
	}
	return response, nil
}

func (s *apiSession) retryAfterRefresh(ctx context.Context, request httpx.Request, denied *httpx.Response) (*httpx.Response, error) {
	token, refreshed, err := s.app.refreshedToken(ctx, s.cfg)
	switch {
	case err != nil && exitcode.CodeOf(err) == "not_signed_in":
		return deniedResponse(denied)
	case err != nil:
		return nil, err
	case !refreshed:
		return deniedResponse(denied)
	}
	client, err := s.app.clientWith(s.cfg, token)
	if err != nil {
		return nil, err
	}
	response, err := client.Do(ctx, request)
	if err != nil {
		return nil, err
	}
	if response.Status == http.StatusUnauthorized {
		return nil, loginRequiredFailure()
	}
	if failure := response.Err(); failure != nil {
		return nil, failure
	}
	return response, nil
}

func deniedResponse(denied *httpx.Response) (*httpx.Response, error) {
	if failure := denied.Err(); failure != nil {
		return nil, failure
	}
	return nil, loginRequiredFailure()
}

func asCallOptions(options verbs.CallOptions) callOptions {
	return callOptions{
		params: options.Params, queries: options.Queries, file: options.File, stdin: options.Stdin,
		body: options.Body, idempotencyKey: options.IdempotencyKey, raw: options.Raw,
	}
}

func (s *apiSession) DryRun() bool { return s.cfg.DryRun }

func (s *apiSession) Send(ctx context.Context, operation string, options verbs.CallOptions) (verbs.Reply, error) {
	response, err := s.send(ctx, operation, asCallOptions(options))
	if err != nil {
		return verbs.Reply{}, err
	}
	return verbs.Reply{Status: response.Status, Body: response.Body, Result: callResult(response)}, nil
}

func (s *apiSession) Preview(operation string, options verbs.CallOptions) (any, error) {
	return s.preview(context.Background(), operation, asCallOptions(options))
}

func (s *apiSession) OpenFile(path string) (*os.File, error) {
	root, err := payload.Root(s.cfg)
	if err != nil {
		return nil, err
	}
	return payload.OpenFile(root, path)
}

func (s *apiSession) Put(ctx context.Context, target string, headers map[string]string, body io.Reader, size int64) (verbs.Reply, error) {
	if err := s.checkStorageTarget(target); err != nil {
		return verbs.Reply{}, err
	}
	header := http.Header{}
	for name, value := range headers {
		header.Set(name, value)
	}
	response, err := s.client.Put(ctx, target, header, body, size)
	if err != nil {
		return verbs.Reply{}, err
	}
	return verbs.Reply{Status: response.Status, Body: response.Body, ETag: response.Header.Get("ETag")}, nil
}

func (a *app) Open(ctx context.Context, label string) (verbs.Session, error) {
	return a.openSession(ctx, label)
}

func (a *app) Emit(label string, result any) error {
	return a.out.Result(label, result)
}

func (a *app) Stderr() io.Writer { return a.env.Stderr }

func (a *app) Sleep(ctx context.Context, delay time.Duration) error {
	if a.env.Sleep != nil {
		return a.env.Sleep(ctx, delay)
	}
	timer := time.NewTimer(delay)
	defer timer.Stop()
	select {
	case <-ctx.Done():
		return ctx.Err()
	case <-timer.C:
		return nil
	}
}

func (a *app) Interruptible(ctx context.Context) (context.Context, context.CancelFunc) {
	return signal.NotifyContext(ctx, os.Interrupt, syscall.SIGTERM)
}

func (s *apiSession) checkStorageTarget(target string) error {
	refuse := func(message string) error {
		return exitcode.New(exitcode.Network, "upload_address_refused", message)
	}
	parsed, err := url.Parse(target)
	if err != nil || parsed.Hostname() == "" {
		return refuse("the upload address is not a valid URL")
	}
	devServer := s.cfg.Server.Scheme == "http" && isLoopbackHost(s.cfg.Server.Hostname())
	if devServer && (parsed.Scheme == "http" || parsed.Scheme == "https") {
		return nil
	}
	if parsed.Scheme != "https" {
		return refuse("the upload address must use https")
	}
	host := strings.ToLower(parsed.Hostname())
	if host == "localhost" || strings.HasSuffix(host, ".localhost") || strings.HasSuffix(host, ".internal") || strings.HasSuffix(host, ".local") {
		return refuse("the upload address points at a local or internal host")
	}
	if address, err := netip.ParseAddr(host); err == nil {
		if address.IsLoopback() || address.IsPrivate() || address.IsLinkLocalUnicast() || address.IsLinkLocalMulticast() || address.IsUnspecified() || address.IsMulticast() {
			return refuse("the upload address points at a private or local network address")
		}
	}
	return nil
}

func isLoopbackHost(host string) bool {
	if strings.EqualFold(host, "localhost") {
		return true
	}
	address, err := netip.ParseAddr(host)
	return err == nil && address.IsLoopback()
}
