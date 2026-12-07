package credstore

import (
	"net/url"
	"strings"
	"time"
)

const (
	ClientID       = "reelbolt-cli"
	MethodOAuth    = "oauth"
	MethodAPIKey   = "apikey"
	keyringService = "reelbolt-cli"
)

type Record struct {
	Server       string    `json:"server"`
	ClientID     string    `json:"clientId"`
	Method       string    `json:"method"`
	AccessToken  string    `json:"accessToken"`
	RefreshToken string    `json:"refreshToken,omitempty"`
	Scope        string    `json:"scope,omitempty"`
	ExpiresAt    time.Time `json:"expiresAt,omitempty"`
	StoredAt     time.Time `json:"storedAt"`
}

func (r Record) Scopes() []string {
	return strings.Fields(r.Scope)
}

func Origin(server *url.URL) string {
	copied := *server
	copied.Scheme = strings.ToLower(copied.Scheme)
	copied.Host = strings.ToLower(copied.Host)
	copied.Path = strings.TrimRight(copied.Path, "/")
	copied.RawPath = ""
	copied.RawQuery = ""
	copied.Fragment = ""
	copied.User = nil
	return copied.String()
}
