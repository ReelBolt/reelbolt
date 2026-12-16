package ui

import (
	"context"
	"errors"
	"net"
	"net/http"
	"net/url"
	"strings"
	"syscall"
	"time"

	"github.com/ReelBolt/reelbolt/runner/internal/config"
	"github.com/ReelBolt/reelbolt/runner/internal/identity"
)

const (
	envTranscriptionEndpoint       = "REELBOLT_TRANSCRIPTION_ENDPOINT"
	envTranscriptionModel          = "REELBOLT_TRANSCRIPTION_MODEL"
	envTranscriptionKeyStdin       = "REELBOLT_TRANSCRIPTION_KEY_STDIN"
	envTranscriptionKeyUnavailable = "REELBOLT_TRANSCRIPTION_KEY_UNAVAILABLE"

	aiKeysTestTimeout = 10 * time.Second
	aiKeysMaxKeyBytes = 512
	aiKeysHintMinLen  = 16
)

const (
	aiKeysUnavailable = "AI keys aren't available in this window."
	aiKeysSavedMsg    = "Saved. The editor uses it the next time it starts."
	aiKeysRemovedMsg  = "The key was removed from this computer."
	aiKeysReadMsg     = "Your saved key could not be read from this computer's credential store. Unlock it, or add the key again."
	aiKeysHostMsg     = "The provider address changed, so the saved key was removed. Paste the key again to use it with the new address."
	aiKeysStoreMsg    = "This computer's credential store refused the key. Unlock it and try again."
)

type AIKeysHost interface {
	Settings() (config.Transcription, error)
	Save(t config.Transcription) error
	Key(host string) (string, error)
	SetKey(key, host string) error
	DeleteKey() error
}

type AIKeysDoc struct {
	Available bool   `json:"available"`
	Endpoint  string `json:"endpoint"`
	Model     string `json:"model"`
	KeySaved  bool   `json:"keySaved"`
	KeyHint   string `json:"keyHint,omitempty"`
	KeyError  string `json:"keyError,omitempty"`
}

type AIKeysPatch struct {
	Endpoint string `json:"endpoint"`
	Model    string `json:"model"`
	APIKey   string `json:"apiKey,omitempty"`
}

type AIKeysResult struct {
	OK      bool      `json:"ok"`
	Message string    `json:"message,omitempty"`
	Doc     AIKeysDoc `json:"doc"`
}

type shellAIKeys struct{ secrets *identity.SecretStore }

func (h shellAIKeys) Settings() (config.Transcription, error) {
	c, err := config.Load()
	if err != nil {
		return config.Transcription{}, err
	}
	return c.Transcription, nil
}

func (h shellAIKeys) Save(t config.Transcription) error {
	c, err := config.Load()
	if err != nil {
		return err
	}
	if err := c.SetTranscription(t); err != nil {
		return err
	}
	return c.Save()
}

func (h shellAIKeys) Key(host string) (string, error) {
	k, err := h.secrets.Get(identity.TranscriptionKeyUser)
	if errors.Is(err, identity.ErrNoSecret) {
		return "", nil
	}
	if err != nil {
		return "", err
	}
	bound, err := h.secrets.Get(identity.TranscriptionKeyHostUser)
	if errors.Is(err, identity.ErrNoSecret) {
		return "", nil
	}
	if err != nil {
		return "", err
	}
	if bound != host {
		return "", nil
	}
	return k, nil
}

func (h shellAIKeys) SetKey(key, host string) error {
	if err := h.secrets.Set(identity.TranscriptionKeyHostUser, host); err != nil {
		return err
	}
	if err := h.secrets.Set(identity.TranscriptionKeyUser, key); err != nil {
		_ = h.secrets.Delete(identity.TranscriptionKeyHostUser)
		return err
	}
	return nil
}

func (h shellAIKeys) DeleteKey() error {
	err := h.secrets.Delete(identity.TranscriptionKeyUser)
	if herr := h.secrets.Delete(identity.TranscriptionKeyHostUser); err == nil {
		err = herr
	}
	return err
}

func (a *App) aiKeys() AIKeysHost {
	if a.opts.AIKeys != nil {
		return a.opts.AIKeys
	}
	return shellAIKeys{identity.NewSecretStore()}
}

func keyHint(key string) string {
	if len(key) < aiKeysHintMinLen {
		return ""
	}
	return "..." + key[len(key)-4:]
}

func (a *App) AIKeys() AIKeysDoc {
	h := a.aiKeys()
	set, err := h.Settings()
	if err != nil {
		return AIKeysDoc{}
	}
	key, kerr := h.Key(config.EndpointHost(set.Endpoint))
	doc := AIKeysDoc{
		Available: true, Endpoint: set.Endpoint, Model: set.ModelOr(),
		KeySaved: key != "", KeyHint: keyHint(key),
	}
	if kerr != nil {
		doc.KeyError = aiKeysReadMsg
	}
	return doc
}

func aiKeysEndpointMessage(err error) string {
	m := err.Error()
	switch {
	case strings.Contains(m, "https"):
		return "Use an https:// address. Plain http:// is only allowed for a service on this computer."
	case strings.Contains(m, "credentials"):
		return "The address can't contain a user name or password."
	case strings.Contains(m, "query or fragment"):
		return "The address should end at the path, with nothing after a ? or #."
	case strings.Contains(m, "needs a host"):
		return "The address is missing a computer name, for example https://api.openai.com/v1."
	}
	return "That address isn't valid. Try something like https://api.openai.com/v1."
}

func (a *App) SaveAIKeys(p AIKeysPatch) AIKeysResult {
	h := a.aiKeys()
	fail := func(msg string) AIKeysResult {
		return AIKeysResult{Message: msg, Doc: a.AIKeys()}
	}
	if _, err := h.Settings(); err != nil {
		return fail(aiKeysUnavailable)
	}
	next := config.Transcription{Endpoint: strings.TrimRight(strings.TrimSpace(p.Endpoint), "/"), Model: strings.TrimSpace(p.Model)}
	if err := next.Validate(); err != nil {
		return fail(aiKeysEndpointMessage(err))
	}
	key := strings.TrimSpace(p.APIKey)
	if len(key) > aiKeysMaxKeyBytes {
		return fail("That key is too long to be right. Paste it again.")
	}
	prev, _ := h.Settings()
	if err := h.Save(next); err != nil {
		return fail("Those settings couldn't be saved. Check the address and try again.")
	}
	host := config.EndpointHost(next.Endpoint)
	if key != "" {
		if err := h.SetKey(key, host); err != nil {
			_ = h.Save(prev)
			return fail(aiKeysStoreMsg)
		}
		return AIKeysResult{OK: true, Message: aiKeysSavedMsg, Doc: a.AIKeys()}
	}
	if config.EndpointHost(prev.Endpoint) != host {
		if err := h.DeleteKey(); err != nil {
			_ = h.Save(prev)
			return fail(aiKeysStoreMsg)
		}
		return AIKeysResult{OK: true, Message: aiKeysHostMsg, Doc: a.AIKeys()}
	}
	return AIKeysResult{OK: true, Message: aiKeysSavedMsg, Doc: a.AIKeys()}
}

func (a *App) RemoveAIKey() AIKeysResult {
	if err := a.aiKeys().DeleteKey(); err != nil {
		return AIKeysResult{Message: aiKeysStoreMsg, Doc: a.AIKeys()}
	}
	return AIKeysResult{OK: true, Message: aiKeysRemovedMsg, Doc: a.AIKeys()}
}

func (a *App) TestAIKeys(ctx context.Context) AIKeysResult {
	h := a.aiKeys()
	fail := func(msg string) AIKeysResult {
		return AIKeysResult{Message: msg, Doc: a.AIKeys()}
	}
	set, err := h.Settings()
	if err != nil {
		return fail(aiKeysUnavailable)
	}
	if set.Endpoint == "" {
		return fail("Add the provider's address first.")
	}
	key, err := h.Key(config.EndpointHost(set.Endpoint))
	if err != nil {
		return fail(aiKeysReadMsg)
	}
	if key == "" {
		return fail("Add the API key first.")
	}
	res := a.probeProvider(ctx, set.Endpoint, key)
	return AIKeysResult{OK: res.OK, Message: res.Message, Doc: a.AIKeys()}
}

type probeResult struct {
	OK      bool
	Message string
}

func (a *App) probeProvider(ctx context.Context, endpoint, key string) probeResult {
	fail := func(msg string) probeResult { return probeResult{Message: msg} }
	base, err := config.ParseTranscriptionEndpoint(endpoint)
	if err != nil {
		return fail(aiKeysEndpointMessage(err))
	}
	target := *base
	target.Path = strings.TrimRight(target.Path, "/") + "/models"
	ctx, cancel := context.WithTimeout(ctx, aiKeysTestTimeout)
	defer cancel()
	req, err := http.NewRequestWithContext(ctx, http.MethodGet, target.String(), nil)
	if err != nil {
		return fail("That address isn't valid.")
	}
	req.Header.Set("Authorization", "Bearer "+key)
	client := a.opts.AIKeysClient
	if client == nil {
		client = newAIKeysClient()
	}
	c := *client
	c.CheckRedirect = func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse }
	resp, err := c.Do(req)
	if err != nil && strings.Contains(err.Error(), "address refused") {
		return fail("That address points to a private or internal computer, so it was not contacted.")
	}
	if err != nil {
		return fail("Couldn't reach " + hostOf(base) + ". Check the address and your connection.")
	}
	defer resp.Body.Close()
	switch {
	case resp.StatusCode >= 200 && resp.StatusCode < 300:
		return probeResult{OK: true, Message: "Connected. The provider accepted the key."}
	case resp.StatusCode == http.StatusUnauthorized || resp.StatusCode == http.StatusForbidden:
		return fail("The provider rejected the key.")
	default:
		return fail("The provider answered with an unexpected status. Check the address.")
	}
}

func hostOf(u *url.URL) string { return u.Host }

type TranscriptionLaunch struct {
	Env    []string
	Key    string
	Config *AIConfigDoc
	Close  func()
}

func transcriptionEnv(settings func() (config.Transcription, error), key func(host string) (string, error)) TranscriptionLaunch {
	set, err := settings()
	if err != nil || strings.TrimSpace(set.Endpoint) == "" {
		return TranscriptionLaunch{}
	}
	k, err := key(config.EndpointHost(set.Endpoint))
	if err != nil {
		return TranscriptionLaunch{Env: []string{envTranscriptionKeyUnavailable + "=1"}}
	}
	if k == "" {
		return TranscriptionLaunch{}
	}
	return TranscriptionLaunch{
		Env: []string{
			envTranscriptionEndpoint + "=" + set.Endpoint,
			envTranscriptionModel + "=" + set.ModelOr(),
			envTranscriptionKeyStdin + "=1",
		},
		Key: k,
	}
}

func defaultTranscriptionEnv() TranscriptionLaunch {
	return defaultAILaunch()
}

func refuseInternalDial(allowLoopback bool) func(network, address string, c syscall.RawConn) error {
	return func(_, address string, _ syscall.RawConn) error {
		host, _, err := net.SplitHostPort(address)
		if err != nil {
			return errors.New("address refused")
		}
		ip := net.ParseIP(host)
		if config.IsInternalIP(ip) || (!allowLoopback && ip != nil && ip.IsLoopback()) {
			return errors.New("address refused")
		}
		return nil
	}
}

func isLiteralLoopback(host string) bool {
	if strings.EqualFold(host, "localhost") {
		return true
	}
	ip := net.ParseIP(host)
	return ip != nil && ip.IsLoopback()
}

func newAIKeysClient() *http.Client {
	strict := &net.Dialer{Timeout: aiKeysTestTimeout, Control: refuseInternalDial(false)}
	local := &net.Dialer{Timeout: aiKeysTestTimeout, Control: refuseInternalDial(true)}
	dial := func(ctx context.Context, network, address string) (net.Conn, error) {
		host, _, err := net.SplitHostPort(address)
		if err == nil && isLiteralLoopback(host) {
			return local.DialContext(ctx, network, address)
		}
		return strict.DialContext(ctx, network, address)
	}
	return &http.Client{Transport: &http.Transport{DialContext: dial}}
}
