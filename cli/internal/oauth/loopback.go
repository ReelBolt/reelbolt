package oauth

import (
	"bufio"
	"context"
	"crypto/subtle"
	"fmt"
	"io"
	"net"
	"net/http"
	"net/url"
	"strings"
	"sync"
	"time"

	"github.com/ReelBolt/reelbolt/cli/internal/credstore"
	"github.com/ReelBolt/reelbolt/cli/internal/exitcode"
)

const (
	callbackPath        = "/callback"
	DefaultLoginTimeout = 5 * time.Minute
)

type LoopbackOptions struct {
	Scope     string
	NoBrowser bool
	Open      func(target string) error
	Stdin     io.Reader
	Out       io.Writer
	Timeout   time.Duration
}

type callbackResult struct {
	code string
	err  error
}

func checkCallback(query url.Values, state string) callbackResult {
	if subtle.ConstantTimeCompare([]byte(query.Get("state")), []byte(state)) != 1 {
		return callbackResult{err: exitcode.New(exitcode.Auth, "state_mismatch", "the sign-in answer did not carry the expected state; it was refused")}
	}
	if code := query.Get("error"); code != "" {
		return callbackResult{err: exitcode.New(exitcode.Auth, "authorization_refused", fmt.Sprintf("the server refused the sign-in: %s", code))}
	}
	code := query.Get("code")
	if code == "" {
		return callbackResult{err: exitcode.New(exitcode.Auth, "callback_invalid", "the sign-in answer carried no code")}
	}
	return callbackResult{code: code}
}

func parsePastedCallback(raw, redirectURI, state string) callbackResult {
	parsed, err := url.Parse(strings.TrimSpace(raw))
	if err != nil || parsed.Scheme+"://"+parsed.Host+parsed.Path != redirectURI {
		return callbackResult{err: exitcode.New(exitcode.Auth, "callback_invalid", "the pasted address is not the sign-in callback address")}
	}
	return checkCallback(parsed.Query(), state)
}

func (c *Client) authorizeURL(redirectURI, scope, state, challenge string) string {
	query := url.Values{
		"response_type":         {"code"},
		"client_id":             {credstore.ClientID},
		"redirect_uri":          {redirectURI},
		"scope":                 {scope},
		"state":                 {state},
		"code_challenge":        {challenge},
		"code_challenge_method": {"S256"},
	}
	target := c.Server.JoinPath(basePath + "authorize")
	target.RawQuery = query.Encode()
	return target.String()
}

func (c *Client) LoopbackLogin(ctx context.Context, options LoopbackOptions) (Tokens, error) {
	verifier, challenge, err := NewPKCE()
	if err != nil {
		return Tokens{}, exitcode.Wrap(exitcode.Unexpected, "random_unavailable", err)
	}
	state, err := randomString(24)
	if err != nil {
		return Tokens{}, exitcode.Wrap(exitcode.Unexpected, "random_unavailable", err)
	}
	listener, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		return Tokens{}, exitcode.Wrap(exitcode.Unexpected, "loopback_unavailable", err)
	}
	redirectURI := fmt.Sprintf("http://%s%s", listener.Addr().String(), callbackPath)
	results := make(chan callbackResult, 2)
	var once sync.Once
	deliver := func(result callbackResult) {
		once.Do(func() { results <- result })
	}
	mux := http.NewServeMux()
	mux.HandleFunc(callbackPath, func(w http.ResponseWriter, r *http.Request) {
		if r.Method != http.MethodGet {
			http.Error(w, "method not allowed", http.StatusMethodNotAllowed)
			return
		}
		if r.Host != listener.Addr().String() {
			http.Error(w, "unexpected host", http.StatusBadRequest)
			return
		}
		result := checkCallback(r.URL.Query(), state)
		if exitcode.CodeOf(result.err) == "state_mismatch" {
			http.Error(w, "Sign-in answer refused. Return to the terminal.", http.StatusBadRequest)
			return
		}
		status, message := http.StatusOK, "Signed in. You can close this tab and return to the terminal."
		if result.err != nil {
			status, message = http.StatusBadRequest, "Sign-in failed. Return to the terminal."
		}
		w.Header().Set("Content-Type", "text/plain; charset=utf-8")
		w.Header().Set("Cache-Control", "no-store")
		w.WriteHeader(status)
		_, _ = io.WriteString(w, message)
		deliver(result)
	})
	server := &http.Server{Handler: mux, ReadHeaderTimeout: 10 * time.Second}
	go func() { _ = server.Serve(listener) }()
	defer func() {
		shutdown, cancel := context.WithTimeout(context.Background(), time.Second)
		defer cancel()
		_ = server.Shutdown(shutdown)
	}()

	target := c.authorizeURL(redirectURI, options.Scope, state, challenge)
	if err := announceLogin(options, target); err != nil {
		return Tokens{}, err
	}
	if options.NoBrowser && options.Stdin != nil {
		go func() {
			line, _ := bufio.NewReader(options.Stdin).ReadString('\n')
			if strings.TrimSpace(line) != "" {
				if pasted := parsePastedCallback(line, redirectURI, state); exitcode.CodeOf(pasted.err) != "state_mismatch" {
					deliver(pasted)
				} else {
					fmt.Fprintln(options.Out, "That address carries the wrong state and was refused.")
				}
			}
		}()
	}

	timeout := options.Timeout
	if timeout <= 0 {
		timeout = DefaultLoginTimeout
	}
	waitCtx, cancel := context.WithTimeout(ctx, timeout)
	defer cancel()
	var result callbackResult
	select {
	case result = <-results:
	case <-waitCtx.Done():
		return Tokens{}, exitcode.New(exitcode.Auth, "login_timeout", "no sign-in answer arrived before the timeout; run reelbolt auth login again")
	}
	if result.err != nil {
		return Tokens{}, result.err
	}
	return c.tokenRequest(ctx, url.Values{
		"grant_type":    {"authorization_code"},
		"code":          {result.code},
		"redirect_uri":  {redirectURI},
		"code_verifier": {verifier},
	})
}

func announceLogin(options LoopbackOptions, target string) error {
	if options.NoBrowser {
		fmt.Fprintf(options.Out, "Open this address in a browser and approve the sign-in:\n\n%s\n\nIf the browser is on another machine, paste the address it ends on here and press Enter.\n", target)
		return nil
	}
	if options.Open != nil {
		if err := options.Open(target); err == nil {
			fmt.Fprintln(options.Out, "Waiting for the browser to approve the sign-in. If no browser opened, rerun with --no-browser or --device.")
			return nil
		}
	}
	fmt.Fprintf(options.Out, "No browser could be opened. Open this address to approve the sign-in:\n\n%s\n", target)
	return nil
}
