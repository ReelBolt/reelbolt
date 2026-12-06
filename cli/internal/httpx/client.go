package httpx

import (
	"bytes"
	"context"
	"crypto/sha256"
	"crypto/tls"
	"crypto/x509"
	"encoding/hex"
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

	"github.com/ReelBolt/reelbolt/cli/internal/exitcode"
	"github.com/ReelBolt/reelbolt/cli/internal/version"
)

const (
	DefaultTimeout  = 30 * time.Second
	DefaultMaxBody  = 32 << 20
	maxRedirects    = 5
	putTimeout      = 30 * time.Minute
	redactedValue   = "[redacted]"
	authHeader      = "Authorization"
	userAgentHeader = "User-Agent"
)

var authFailureCodes = map[string]bool{
	"insufficient_scope": true,
	"api_key_required":   true,
	"invalid_api_key":    true,
	"api_key_expired":    true,
	"api_key_revoked":    true,
	"invalid_token":      true,
	"scope_missing":      true,
}

var sensitiveHeaders = map[string]bool{
	"Authorization":       true,
	"Proxy-Authorization": true,
	"Cookie":              true,
	"X-Api-Key":           true,
}

type Options struct {
	Server  *url.URL
	Proxy   string
	NoProxy bool
	CACert  string
	APIKey  string
	Timeout time.Duration
	MaxBody int64
	Trace   func(method, path string, status int)
}

type Client struct {
	http    *http.Client
	server  *url.URL
	apiKey  string
	maxBody int64
	trace   func(method, path string, status int)
	proxy   string
	noProxy bool
}

type Request struct {
	Method string
	Path   string
	Query  url.Values
	Header http.Header
	Body   []byte
}

type Response struct {
	Status int
	Header http.Header
	Body   []byte
}

type Preview struct {
	Method     string            `json:"method"`
	URL        string            `json:"url"`
	Headers    map[string]string `json:"headers"`
	BodyBytes  int               `json:"bodyBytes,omitempty"`
	BodySHA256 string            `json:"bodySha256,omitempty"`
}

func New(options Options) (*Client, error) {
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
	pool, err := certPool(options.CACert)
	if err != nil {
		return nil, err
	}
	transport.TLSClientConfig = &tls.Config{RootCAs: pool, MinVersion: tls.VersionTLS12}
	timeout := options.Timeout
	if timeout <= 0 {
		timeout = DefaultTimeout
	}
	maxBody := options.MaxBody
	if maxBody <= 0 {
		maxBody = DefaultMaxBody
	}
	return &Client{
		http:    &http.Client{Transport: transport, Timeout: timeout, CheckRedirect: checkRedirect},
		server:  options.Server,
		apiKey:  options.APIKey,
		maxBody: maxBody,
		trace:   options.Trace,
		proxy:   options.Proxy,
		noProxy: options.NoProxy,
	}, nil
}

func certPool(extra string) (*x509.CertPool, error) {
	pool, err := x509.SystemCertPool()
	if err != nil || pool == nil {
		pool = x509.NewCertPool()
	}
	if extra == "" {
		return pool, nil
	}
	pem, err := os.ReadFile(extra)
	if err != nil {
		return nil, exitcode.New(exitcode.Usage, "ca_cert_unreadable", "cannot read the CA certificate file: "+extra)
	}
	if !pool.AppendCertsFromPEM(pem) {
		return nil, exitcode.New(exitcode.Usage, "ca_cert_invalid", "the CA certificate file holds no PEM certificate: "+extra)
	}
	return pool, nil
}

func checkRedirect(req *http.Request, via []*http.Request) error {
	if len(via) >= maxRedirects {
		return exitcode.New(exitcode.Network, "too_many_redirects", "the server redirected too many times")
	}
	origin := via[0].URL
	if origin.Scheme == "https" && req.URL.Scheme != "https" {
		return exitcode.New(exitcode.Network, "redirect_downgrade", "the server redirected from https to plain http")
	}
	if origin.Scheme != req.URL.Scheme || origin.Host != req.URL.Host {
		req.Header.Del(authHeader)
	}
	return nil
}

func (c *Client) ProxySource() string {
	switch {
	case c.noProxy:
		return "none (--no-proxy)"
	case c.proxy != "":
		parsed, err := url.Parse(c.proxy)
		if err != nil {
			return "--proxy"
		}
		return "--proxy " + parsed.Redacted()
	}
	names := []string{"HTTP_PROXY", "http_proxy"}
	if c.server.Scheme == "https" {
		names = []string{"HTTPS_PROXY", "https_proxy", "HTTP_PROXY", "http_proxy"}
	}
	for _, name := range names {
		if os.Getenv(name) != "" {
			return "env " + name
		}
	}
	return "none"
}

func (c *Client) build(ctx context.Context, request Request) (*http.Request, error) {
	target := c.server.JoinPath(strings.TrimPrefix(request.Path, "/"))
	if len(request.Query) > 0 {
		target.RawQuery = request.Query.Encode()
	}
	var body io.Reader
	if request.Body != nil {
		body = bytes.NewReader(request.Body)
	}
	built, err := http.NewRequestWithContext(ctx, request.Method, target.String(), body)
	if err != nil {
		return nil, exitcode.Wrap(exitcode.Unexpected, "request_invalid", err)
	}
	for name, values := range request.Header {
		for _, value := range values {
			built.Header.Add(name, value)
		}
	}
	built.Header.Set(userAgentHeader, version.UserAgent())
	built.Header.Set("Accept", "application/json")
	if request.Body != nil {
		built.Header.Set("Content-Type", "application/json")
	}
	if c.apiKey != "" {
		built.Header.Set(authHeader, "Bearer "+c.apiKey)
	}
	return built, nil
}

func (c *Client) Preview(request Request) (Preview, error) {
	built, err := c.build(context.Background(), request)
	if err != nil {
		return Preview{}, err
	}
	headers := map[string]string{}
	for name, values := range built.Header {
		value := strings.Join(values, ", ")
		if sensitiveHeaders[http.CanonicalHeaderKey(name)] {
			value = redactedValue
		}
		headers[name] = value
	}
	preview := Preview{Method: built.Method, URL: built.URL.Redacted(), Headers: headers}
	if len(request.Body) > 0 {
		sum := sha256.Sum256(request.Body)
		preview.BodyBytes = len(request.Body)
		preview.BodySHA256 = hex.EncodeToString(sum[:])
	}
	return preview, nil
}

func (c *Client) Do(ctx context.Context, request Request) (*Response, error) {
	built, err := c.build(ctx, request)
	if err != nil {
		return nil, err
	}
	reply, err := c.http.Do(built)
	if err != nil {
		return nil, classify(err)
	}
	defer reply.Body.Close()
	body, err := io.ReadAll(io.LimitReader(reply.Body, c.maxBody+1))
	if err != nil {
		return nil, classify(err)
	}
	if int64(len(body)) > c.maxBody {
		return nil, exitcode.New(exitcode.Network, "response_too_large", fmt.Sprintf("the response exceeds the %d byte limit", c.maxBody))
	}
	if c.trace != nil {
		c.trace(built.Method, built.URL.Path, reply.StatusCode)
	}
	return &Response{Status: reply.StatusCode, Header: reply.Header, Body: body}, nil
}

func (c *Client) Put(ctx context.Context, target string, header http.Header, body io.Reader, size int64) (*Response, error) {
	built, err := http.NewRequestWithContext(ctx, http.MethodPut, target, body)
	if err != nil {
		return nil, exitcode.Wrap(exitcode.Usage, "upload_address_invalid", err)
	}
	for name, values := range header {
		if strings.EqualFold(name, authHeader) {
			continue
		}
		for _, value := range values {
			built.Header.Add(name, value)
		}
	}
	built.Header.Set(userAgentHeader, version.UserAgent())
	built.ContentLength = size
	transfer := *c.http
	transfer.Timeout = putTimeout
	reply, err := transfer.Do(built)
	if err != nil {
		var failed *url.Error
		if errors.As(err, &failed) {
			if parsed, parseErr := url.Parse(failed.URL); parseErr == nil {
				parsed.RawQuery, parsed.Fragment, parsed.User = "", "", nil
				failed.URL = parsed.String()
			}
		}
		return nil, classify(err)
	}
	defer reply.Body.Close()
	answer, err := io.ReadAll(io.LimitReader(reply.Body, 1<<20))
	if err != nil {
		return nil, classify(err)
	}
	if c.trace != nil {
		c.trace(built.Method, built.URL.Host, reply.StatusCode)
	}
	return &Response{Status: reply.StatusCode, Header: reply.Header, Body: answer}, nil
}

func classify(err error) error {
	if typed := exitcode.As(err); typed != nil {
		return typed
	}
	var unknown x509.UnknownAuthorityError
	if errors.As(err, &unknown) {
		return exitcode.Wrap(exitcode.Network, "tls_unknown_authority", fmt.Errorf("the server certificate is signed by an authority this machine does not trust; add the issuing CA with --ca-cert or REELBOLT_CA_CERT (%w)", err))
	}
	var verify *tls.CertificateVerificationError
	if errors.As(err, &verify) {
		return exitcode.Wrap(exitcode.Network, "tls_certificate_invalid", fmt.Errorf("the server certificate was rejected: %w", err))
	}
	var netErr net.Error
	if errors.Is(err, context.DeadlineExceeded) || (errors.As(err, &netErr) && netErr.Timeout()) {
		return exitcode.Wrap(exitcode.Network, "network_timeout", fmt.Errorf("no answer from the server before the timeout: %w", err))
	}
	return exitcode.Wrap(exitcode.Network, "network_unreachable", fmt.Errorf("cannot reach the server or proxy: %w", err))
}

func (r *Response) Err() error {
	if r.Status < 400 {
		return nil
	}
	var envelope struct {
		Error json.RawMessage `json:"error"`
	}
	var detail struct {
		Code    string `json:"code"`
		Message string `json:"message"`
	}
	_ = json.Unmarshal(r.Body, &envelope)
	_ = json.Unmarshal(envelope.Error, &detail)
	fallback := fmt.Sprintf("http_%d", r.Status)
	message := detail.Message
	if message == "" {
		message = fmt.Sprintf("the server answered HTTP %d", r.Status)
	}
	exit := exitcode.Refused
	switch {
	case r.Status == http.StatusUnauthorized:
		exit, fallback = exitcode.Auth, "unauthorized"
	case r.Status == http.StatusForbidden:
		exit, fallback = exitcode.Refused, "forbidden"
		if authFailureCodes[detail.Code] {
			exit = exitcode.Auth
		}
	case r.Status >= 500:
		exit, fallback = exitcode.Network, "server_error"
	}
	code := detail.Code
	if code == "" {
		code = fallback
	}
	failure := exitcode.New(exit, code, message)
	if len(envelope.Error) > 0 && detail.Code != "" {
		failure.Detail = envelope.Error
	}
	return failure
}
