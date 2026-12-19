package oauth

import (
	"context"
	"crypto/tls"
	"crypto/x509"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net"
	"net/http"
	"net/url"
	"os"
	"strings"
	"time"

	"github.com/ReelBolt/reelbolt/cli/internal/credstore"
	"github.com/ReelBolt/reelbolt/cli/internal/exitcode"
	"github.com/ReelBolt/reelbolt/cli/internal/version"
)

const (
	basePath         = "api/public/v1/oauth/"
	maxResponseBytes = 1 << 20
	requestTimeout   = 30 * time.Second
)

var DefaultScopes = []string{
	"projects.read", "projects.write",
	"files.read", "files.write",
	"workflows.read", "workflows.write",
	"runs.read", "runs.execute",
	"outputs.read",
	"timelines.read", "timelines.write",
}

type Tokens struct {
	AccessToken  string `json:"access_token"`
	RefreshToken string `json:"refresh_token"`
	Scope        string `json:"scope"`
	ExpiresIn    int    `json:"expires_in"`
}

type ServerError struct {
	Status      int
	Code        string
	Description string
}

func (e *ServerError) Error() string {
	if e.Description != "" {
		return fmt.Sprintf("%s: %s", e.Code, e.Description)
	}
	return e.Code
}

type Client struct {
	Server       *url.URL
	HTTP         *http.Client
	Sleep        func(ctx context.Context, d time.Duration) error
	DeviceExpiry time.Duration
}

type HTTPOptions struct {
	Proxy   string
	NoProxy bool
	CACert  string
}

func NewHTTPClient(options HTTPOptions) (*http.Client, error) {
	transport := http.DefaultTransport.(*http.Transport).Clone()
	switch {
	case options.NoProxy:
		transport.Proxy = nil
	case options.Proxy != "":
		proxyURL, err := url.Parse(options.Proxy)
		if err != nil {
			return nil, exitcode.New(exitcode.Usage, "proxy_invalid", "the proxy URL is not valid")
		}
		transport.Proxy = http.ProxyURL(proxyURL)
	}
	pool, err := x509.SystemCertPool()
	if err != nil || pool == nil {
		pool = x509.NewCertPool()
	}
	if options.CACert != "" {
		pem, err := os.ReadFile(options.CACert)
		if err != nil {
			return nil, exitcode.New(exitcode.Usage, "ca_cert_unreadable", "the CA bundle cannot be read")
		}
		if !pool.AppendCertsFromPEM(pem) {
			return nil, exitcode.New(exitcode.Usage, "ca_cert_invalid", "the CA bundle holds no certificate")
		}
	}
	transport.TLSClientConfig = &tls.Config{RootCAs: pool, MinVersion: tls.VersionTLS12}
	return &http.Client{
		Transport:     transport,
		Timeout:       requestTimeout,
		CheckRedirect: func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse },
	}, nil
}

func (c *Client) endpoint(name string) string {
	return c.Server.JoinPath(basePath + name).String()
}

func (c *Client) sleep(ctx context.Context, d time.Duration) error {
	if c.Sleep != nil {
		return c.Sleep(ctx, d)
	}
	timer := time.NewTimer(d)
	defer timer.Stop()
	select {
	case <-ctx.Done():
		return ctx.Err()
	case <-timer.C:
		return nil
	}
}

func (c *Client) post(ctx context.Context, name string, form url.Values) (int, []byte, error) {
	request, err := http.NewRequestWithContext(ctx, http.MethodPost, c.endpoint(name), strings.NewReader(form.Encode()))
	if err != nil {
		return 0, nil, exitcode.Wrap(exitcode.Unexpected, "request_invalid", err)
	}
	request.Header.Set("Content-Type", "application/x-www-form-urlencoded")
	request.Header.Set("Accept", "application/json")
	request.Header.Set("User-Agent", version.UserAgent())
	reply, err := c.HTTP.Do(request)
	if err != nil {
		return 0, nil, networkError(err)
	}
	defer reply.Body.Close()
	if reply.StatusCode >= 300 && reply.StatusCode < 400 {
		location := reply.Header.Get("Location")
		if location == "" {
			location = fmt.Sprintf("HTTP %d", reply.StatusCode)
		}
		return reply.StatusCode, nil, exitcode.New(exitcode.Network, "server_redirected", "the server redirected the request to "+location)
	}
	body, err := io.ReadAll(io.LimitReader(reply.Body, maxResponseBytes))
	if err != nil {
		return 0, nil, networkError(err)
	}
	return reply.StatusCode, body, nil
}

func networkError(err error) error {
	var urlErr *url.Error
	if errors.As(err, &urlErr) {
		err = urlErr.Err
	}
	var netErr net.Error
	if errors.Is(err, context.DeadlineExceeded) || (errors.As(err, &netErr) && netErr.Timeout()) {
		return exitcode.New(exitcode.Network, "network_timeout", "no answer from the server before the timeout")
	}
	var unknown x509.UnknownAuthorityError
	if errors.As(err, &unknown) {
		return exitcode.New(exitcode.Network, "tls_unknown_authority", "the server certificate is signed by an authority this machine does not trust; add the issuing CA with --ca-cert or REELBOLT_CA_CERT")
	}
	return exitcode.New(exitcode.Network, "network_unreachable", "cannot reach the server or proxy")
}

func typedServerError(status int, body []byte) error {
	refusal := serverError(status, body)
	exit := exitcode.Auth
	if status >= 500 {
		exit = exitcode.Network
	}
	return &exitcode.Error{Exit: exit, Code: refusal.Code, Message: refusal.Error(), Err: refusal}
}

func serverError(status int, body []byte) *ServerError {
	var envelope struct {
		Error       string `json:"error"`
		Description string `json:"error_description"`
	}
	_ = json.Unmarshal(body, &envelope)
	if envelope.Error == "" {
		envelope.Error = fmt.Sprintf("http_%d", status)
	}
	return &ServerError{Status: status, Code: envelope.Error, Description: envelope.Description}
}

func (c *Client) tokenRequest(ctx context.Context, form url.Values) (Tokens, error) {
	form.Set("client_id", credstore.ClientID)
	status, body, err := c.post(ctx, "token", form)
	if err != nil {
		return Tokens{}, err
	}
	if status != http.StatusOK {
		return Tokens{}, typedServerError(status, body)
	}
	var tokens Tokens
	if err := json.Unmarshal(body, &tokens); err != nil || tokens.AccessToken == "" {
		return Tokens{}, exitcode.New(exitcode.Unexpected, "token_response_invalid", "the server answered the token request with something unreadable")
	}
	return tokens, nil
}

func (c *Client) Refresh(ctx context.Context, refreshToken string) (Tokens, error) {
	return c.tokenRequest(ctx, url.Values{"grant_type": {"refresh_token"}, "refresh_token": {refreshToken}})
}

func (c *Client) Revoke(ctx context.Context, token string) error {
	status, _, err := c.post(ctx, "revoke", url.Values{"token": {token}, "client_id": {credstore.ClientID}})
	if err != nil {
		return err
	}
	if status < 200 || status > 299 {
		return exitcode.New(exitcode.Network, "revoke_failed", fmt.Sprintf("the server answered HTTP %d to the revoke request", status))
	}
	return nil
}
