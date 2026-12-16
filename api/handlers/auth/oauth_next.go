package auth

import (
	"crypto/subtle"
	"encoding/base64"
	"net/http"
	"strings"
	"unicode"
	"unicode/utf8"

	"github.com/ReelBolt/reelbolt/config"
)

const (
	oauthNextCookie = "reelbolt_oauth_next"
	oauthNextMaxLen = 2048
)

func validOAuthNext(next string) bool {
	if len(next) == 0 || len(next) > oauthNextMaxLen || !utf8.ValidString(next) {
		return false
	}
	if next[0] != '/' || strings.HasPrefix(next, "//") {
		return false
	}
	return strings.IndexFunc(next, func(c rune) bool {
		return c == '\\' || unicode.IsSpace(c) || unicode.IsControl(c)
	}) < 0
}

func encodeOAuthNextCookie(state, next string) string {
	return state + ":" + base64.RawURLEncoding.EncodeToString([]byte(next))
}

func setOAuthNextCookie(w http.ResponseWriter, state, next string) {
	http.SetCookie(w, &http.Cookie{
		Name:     oauthNextCookie,
		Value:    encodeOAuthNextCookie(state, next),
		Path:     "/",
		MaxAge:   int(oauthStateTTL.Seconds()),
		HttpOnly: true,
		Secure:   config.Cfg.CookieSecure,
		SameSite: http.SameSiteLaxMode,
	})
}

func takeOAuthNext(w http.ResponseWriter, r *http.Request, provider, state string) string {
	c, err := r.Cookie(oauthNextCookie)
	if err != nil {
		return ""
	}
	http.SetCookie(w, &http.Cookie{
		Name:     oauthNextCookie,
		Path:     "/",
		MaxAge:   -1,
		HttpOnly: true,
		Secure:   config.Cfg.CookieSecure,
		SameSite: http.SameSiteLaxMode,
	})
	bound, encoded, found := strings.Cut(c.Value, ":")
	if !found || state == "" || !oauthStateMatches(r, provider, state) {
		return ""
	}
	if subtle.ConstantTimeCompare([]byte(bound), []byte(state)) != 1 {
		return ""
	}
	if _, deleting := oauthDeleteIntent(r, provider, state); deleting {
		return ""
	}
	raw, err := base64.RawURLEncoding.DecodeString(encoded)
	if err != nil || !validOAuthNext(string(raw)) {
		return ""
	}
	return string(raw)
}
