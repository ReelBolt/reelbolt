package cloudbroker

import (
	"bytes"
	"context"
	"crypto/rand"
	"crypto/sha256"
	"crypto/subtle"
	"encoding/base64"
	"encoding/json"
	"io"
	"net"
	"net/http"
	"regexp"
	"strings"
	"sync"
	"time"

	"github.com/ReelBolt/reelbolt/runner/internal/deviceapi"
)

const (
	pathPrefix        = "/api/v1/device/cloud/"
	tokenBytes        = 32
	headerTimeout     = 90 * time.Second
	idleTimeout       = 60 * time.Second
	totalTimeout      = 30 * time.Minute
	maxResponseBytes  = 1 << 30
	readHeaderTimeout = 10 * time.Second

	CodeNotSignedIn      = "ai_not_signed_in"
	CodeDeviceNotAccepts = "ai_device_not_accepted"
	CodeUnreachable      = "ai_cloud_unreachable"
	CodeResponseTooLarge = "ai_cloud_response_too_large"

	MessageNotSignedIn      = "Sign in to ReelBolt in the app first: Settings > This computer."
	MessageDeviceNotAccepts = "ReelBolt no longer accepts this computer. Sign in again in the app: Settings > This computer."
	MessageUnreachable      = "Couldn't reach ReelBolt. Check your internet connection and try again."
	MessageResponseTooLarge = "ReelBolt sent back more data than this computer accepts."
)

type limits struct {
	maxBytes int64
	header   time.Duration
	idle     time.Duration
	total    time.Duration
}

var defaultLimits = limits{maxBytes: maxResponseBytes, header: headerTimeout, idle: idleTimeout, total: totalTimeout}

type route struct {
	method  string
	pattern *regexp.Regexp
}

var allowed = []route{
	{http.MethodGet, regexp.MustCompile(`^` + pathPrefix + `account$`)},
	{http.MethodPost, regexp.MustCompile(`^` + pathPrefix + `(speech|video|image)/(estimate|start)$`)},
	{http.MethodGet, regexp.MustCompile(`^` + pathPrefix + `jobs/[A-Za-z0-9_-]{1,64}$`)},
	{http.MethodGet, regexp.MustCompile(`^` + pathPrefix + `jobs/[A-Za-z0-9_-]{1,64}/result$`)},
	{http.MethodPost, regexp.MustCompile(`^` + pathPrefix + `jobs/[A-Za-z0-9_-]{1,64}/cancel$`)},
}

type ClientFunc func() (*deviceapi.Client, error)

type Broker struct {
	client   ClientFunc
	upstream *http.Client
	token    [sha256.Size]byte
	rawToken string
	listener net.Listener
	server   *http.Server
	limits   limits
	once     sync.Once
}

func Start(client ClientFunc, upstream *http.Client) (*Broker, error) {
	return start(client, upstream, defaultLimits)
}

func start(client ClientFunc, upstream *http.Client, lim limits) (*Broker, error) {
	raw := make([]byte, tokenBytes)
	if _, err := rand.Read(raw); err != nil {
		return nil, err
	}
	token := base64.RawURLEncoding.EncodeToString(raw)
	ln, err := (&net.ListenConfig{}).Listen(context.Background(), "tcp4", "127.0.0.1:0")
	if err != nil {
		return nil, err
	}
	if upstream == nil {
		upstream = &http.Client{Transport: &http.Transport{
			Proxy:                 http.ProxyFromEnvironment,
			ResponseHeaderTimeout: lim.header,
			IdleConnTimeout:       90 * time.Second,
			TLSHandshakeTimeout:   30 * time.Second,
		}}
	}
	up := *upstream
	up.CheckRedirect = func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse }
	b := &Broker{
		client:   client,
		upstream: &up,
		token:    sha256.Sum256([]byte(token)),
		rawToken: token,
		listener: ln,
		limits:   lim,
	}
	b.server = &http.Server{Handler: http.HandlerFunc(b.serve), ReadHeaderTimeout: readHeaderTimeout, IdleTimeout: idleTimeout}
	go func() { _ = b.server.Serve(ln) }()
	return b, nil
}

func (b *Broker) URL() string { return "http://" + b.listener.Addr().String() }

func (b *Broker) Token() string { return b.rawToken }

func (b *Broker) Close() {
	b.once.Do(func() {
		_ = b.server.Close()
		_ = b.listener.Close()
	})
}

func (b *Broker) authorized(r *http.Request) bool {
	h := r.Header.Get("Authorization")
	const prefix = "Bearer "
	if len(h) <= len(prefix) || !strings.EqualFold(h[:len(prefix)], prefix) {
		return false
	}
	got := sha256.Sum256([]byte(h[len(prefix):]))
	return subtle.ConstantTimeCompare(got[:], b.token[:]) == 1
}

func permitted(method, path string) (known, methodOK bool) {
	for _, rt := range allowed {
		if rt.pattern.MatchString(path) {
			known = true
			if rt.method == method {
				return true, true
			}
		}
	}
	return known, false
}

func writeProblem(w http.ResponseWriter, status int, code, message string) {
	w.Header().Set("Content-Type", "application/json")
	w.Header().Set("Cache-Control", "no-store")
	w.WriteHeader(status)
	enc := json.NewEncoder(w)
	enc.SetEscapeHTML(false)
	_ = enc.Encode(map[string]string{"code": code, "message": message})
}

func (b *Broker) serve(w http.ResponseWriter, r *http.Request) {
	if !b.authorized(r) {
		writeProblem(w, http.StatusUnauthorized, "unauthorized", "The request is not allowed.")
		return
	}
	if r.URL.RawQuery != "" || r.URL.RawPath != "" {
		writeProblem(w, http.StatusNotFound, "not_found", "That route is not available.")
		return
	}
	known, methodOK := permitted(r.Method, r.URL.Path)
	if !known {
		writeProblem(w, http.StatusNotFound, "not_found", "That route is not available.")
		return
	}
	if !methodOK {
		writeProblem(w, http.StatusMethodNotAllowed, "method_not_allowed", "That method is not allowed here.")
		return
	}
	body, err := io.ReadAll(io.LimitReader(r.Body, deviceapi.MaxBodyBytes+1))
	if err != nil {
		writeProblem(w, http.StatusBadRequest, "bad_request", "The request could not be read.")
		return
	}
	if len(body) > deviceapi.MaxBodyBytes {
		writeProblem(w, http.StatusRequestEntityTooLarge, "too_large", "The request is too large.")
		return
	}
	client, err := b.client()
	if err != nil {
		writeProblem(w, http.StatusUnauthorized, CodeNotSignedIn, MessageNotSignedIn)
		return
	}
	ctx, cancel := context.WithTimeout(r.Context(), b.limits.total)
	defer cancel()
	req, err := http.NewRequestWithContext(ctx, r.Method, strings.TrimRight(client.BaseURL, "/")+r.URL.Path, bytes.NewReader(body))
	if err != nil {
		writeProblem(w, http.StatusBadGateway, CodeUnreachable, MessageUnreachable)
		return
	}
	if len(body) > 0 {
		req.Header.Set("Content-Type", "application/json")
	}
	req.Header.Set("Accept", "application/json, */*")
	if err := client.Signer.Sign(req, body); err != nil {
		writeProblem(w, http.StatusUnauthorized, CodeNotSignedIn, MessageNotSignedIn)
		return
	}
	resp, err := b.upstream.Do(req)
	if err != nil {
		writeProblem(w, http.StatusBadGateway, CodeUnreachable, MessageUnreachable)
		return
	}
	defer func() { _ = resp.Body.Close() }()
	if resp.StatusCode == http.StatusUnauthorized {
		writeProblem(w, http.StatusUnauthorized, CodeDeviceNotAccepts, MessageDeviceNotAccepts)
		return
	}
	if resp.ContentLength > b.limits.maxBytes {
		writeProblem(w, http.StatusBadGateway, CodeResponseTooLarge, MessageResponseTooLarge)
		return
	}
	for _, name := range []string{"Content-Type", "Content-Length"} {
		if v := resp.Header.Get(name); v != "" {
			w.Header().Set(name, v)
		}
	}
	w.Header().Set("Cache-Control", "no-store")
	w.WriteHeader(resp.StatusCode)
	if !b.copyStreaming(w, resp.Body, cancel) {
		panic(http.ErrAbortHandler)
	}
}

func (b *Broker) copyStreaming(w http.ResponseWriter, src io.Reader, cancel context.CancelFunc) bool {
	flusher, _ := w.(http.Flusher)
	rc := http.NewResponseController(w)
	stall := time.AfterFunc(b.limits.idle, cancel)
	defer stall.Stop()
	buf := make([]byte, 32<<10)
	var written int64
	for {
		n, err := src.Read(buf)
		stall.Reset(b.limits.idle)
		if n > 0 {
			over := written+int64(n) > b.limits.maxBytes
			if over {
				n = int(b.limits.maxBytes - written)
			}
			written += int64(n)
			_ = rc.SetWriteDeadline(time.Now().Add(b.limits.idle))
			if _, werr := w.Write(buf[:n]); werr != nil {
				return true
			}
			if flusher != nil {
				flusher.Flush()
			}
			if over {
				return false
			}
		}
		if err == io.EOF {
			return true
		}
		if err != nil {
			return false
		}
	}
}
